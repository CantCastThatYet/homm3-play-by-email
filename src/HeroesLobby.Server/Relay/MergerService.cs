using System.Diagnostics;

namespace HeroesLobby.Server.Relay;

/// <summary>
/// Does the day change for players who have left. HD's simultaneous turns pass each player's turn
/// along the colour chain: a player who is done merges the predecessor's turn when it arrives and
/// passes the result on, the last one runs the AI turns and the new day and sends it to all, and
/// the first one, on taking the new day, announces it, which sets the others' day. A seat whose
/// player has gone cannot do its part, so the server does it in a HotA of its own (Merger:Game, a
/// HotA folder with the patch): it takes the seat from the player's End Turn capture as Continue
/// would, lets the engine work through what the relay replays, and leaves. Nobody plays in it.
/// Only the seat that changed the day is captured, since its player cannot replay that; the others
/// keep their End Turn captures and replay the day on their return. Two mergers may run at once:
/// the one that changed the day waits for the first player's announcement, which may need the
/// other.
/// </summary>
public sealed class MergerService(IConfiguration config, RelayHub hub, RelayCaptures captures, LobbyStore lobby, ILogger<MergerService> logger) : BackgroundService
{
    private readonly string? game = config["Merger:Game"];
    private readonly string launcher = config["Merger:Launcher"] ?? "";
    private readonly string server = (config["Merger:Server"] ?? (config["urls"] ?? "http://127.0.0.1:5080").Split(';')[0].Replace("://0.0.0.0:", "://127.0.0.1:")).TrimEnd('/');
    private readonly TimeSpan timeout = TimeSpan.FromSeconds(int.TryParse(config["Merger:TimeoutSeconds"], out var seconds) ? seconds : 900);
    private readonly int parallelGames = Math.Clamp(config.GetValue("Merger:ParallelGames", 1), 1, 8);
    private readonly int warmCount = Math.Clamp(config.GetValue("Merger:WarmWorkers", 0), 0, 16);
    // All scheduling state belongs to the event loop. Producers only signal a rescan.
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly Dictionary<(Guid Game, uint Seat), (DateTimeOffset Retry, int Failures)> attempts = [];
    private readonly Dictionary<(Guid Game, uint Seat), Task<bool>> running = [];
    private readonly Queue<MergerWorker> idle = new();

    private void Signal()
    {
        try { wake.Release(); } catch (SemaphoreFullException) { } // a rescan is already pending
    }

    /// <summary>
    /// Seats the merger should take: away, with their player's account to sign in as, done for the
    /// day (the latest capture is an End Turn of the game's current day, the latest day any seat
    /// was captured at), and either needed by the others (RelaySeatView.MustAct) or, for the first
    /// player, with the new day waiting to be taken and announced (DayWaiting). A seat whose player
    /// saw the frames before leaving did its part live.
    /// </summary>
    public static List<(RelayGameView Game, RelaySeatView Seat)> Pending(IEnumerable<RelayGameView> games, Func<Guid, uint, RelayCapture?> latest) =>
        games.Where(g => g.Started && g.Seats.All(s => s.Prompt == null)).SelectMany(g =>
        {
            var seats = g.Seats.Select(s => (Seat: s, Capture: latest(g.Instance, s.Id))).ToList();
            var today = seats.Where(x => x.Capture is not null).Select(x => (x.Capture!.Month, x.Capture.Week, x.Capture.Day)).DefaultIfEmpty().Max();
            var first = g.Seats.Count == 0 ? 0 : g.Seats.Min(s => s.Colour);
            return seats.Where(x => x.Seat.Away && !x.Seat.LiveOnly && x.Seat.Account is not null && (x.Seat.MustAct || x.Seat.DayWaiting && x.Seat.Colour == first) &&
                    x.Capture is { Kind: "completion" } c && (c.Month, c.Week, c.Day) == today)
                .Select(x => (g, x.Seat));
        }).ToList();

    // The first seat must be able to announce a day while the last seat is waiting for it.
    // Reserve two slots per in-flight game so two unrelated games cannot exhaust the pool.
    public static bool CanStart(Guid gameId, IEnumerable<Guid> active, int limit, IEnumerable<Guid>? waiting = null)
    {
        var groups = active.GroupBy(g => g).ToList();
        var own = groups.FirstOrDefault(g => g.Key == gameId);
        if (own != null) return own.Count() < 2;
        // A game parked on a defender can hold one engine for a long time.
        // Allow at most one such extra engine per configured game slot.
        var parked = groups.Where(g => g.Count() == 1).Select(g => g.Key).Intersect(waiting ?? []).Take(limit).Count();
        return groups.Count - parked < limit;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(game)) return;
        if (!File.Exists(Path.Combine(game, "h3hota HD.exe")) || !File.Exists(Path.Combine(game, "HeroesPost.Native.dll")))
        {
            logger.LogError("Merger disabled. Merger:Game must contain the patched HotA installation");
            return;
        }
        hub.Changed += Signal;
        captures.Stored += Signal;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Schedule(stop);
                    await wake.WaitAsync(TimeSpan.FromSeconds(5), stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not schedule a day change");
                    await Task.Delay(TimeSpan.FromSeconds(5), stop);
                }
            }
        }
        finally
        {
            hub.Changed -= Signal;
            captures.Stored -= Signal;
            foreach (var worker in idle) worker.Dispose();
            await Task.WhenAll(running.Values);
        }
    }

    private async Task Schedule(CancellationToken stop)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, task) in running.Where(pair => pair.Value.IsCompleted).ToArray())
        {
            running.Remove(key);
            if (await task) attempts.Remove(key);
            else
            {
                var failures = attempts.GetValueOrDefault(key).Failures + 1;
                var minutes = Math.Min(60, 1 << Math.Min(6, failures));
                attempts[key] = (now.AddMinutes(minutes), failures);
            }
        }

        foreach (var worker in idle.ToArray())
        {
            idle.Dequeue();
            if (worker.Alive) idle.Enqueue(worker);
            else
            {
                logger.LogWarning("A standby HotA exited before being assigned a game");
                worker.Dispose();
            }
        }

        var games = hub.Games();
        var pending = Pending(games, captures.Latest);
        var waiting = games.Where(g => g.Seats.Any(s => s.Prompt?.Opponent is { } id && running.ContainsKey((g.Instance, id))))
            .Select(g => g.Instance).ToHashSet();
        foreach (var key in attempts.Keys.Where(k => !pending.Any(p => (p.Game.Instance, p.Seat.Id) == k)).ToList()) attempts.Remove(key);
        foreach (var (g, seat) in pending.OrderByDescending(p => p.Seat.DayWaiting))
        {
            var key = (g.Instance, seat.Id);
            if (running.ContainsKey(key) || attempts.GetValueOrDefault(key).Retry > now ||
                !CanStart(g.Instance, running.Keys.Select(k => k.Game), parallelGames, waiting)) continue;
            var worker = idle.TryDequeue(out var ready) ? ready : null;
            var task = RunAsync(g, seat, worker, stop);
            running.Add(key, task);
            _ = task.ContinueWith(_ => Signal(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        while (idle.Count < warmCount && idle.Count + running.Count < 2 * parallelGames)
            idle.Enqueue(NewWorker());
    }

    private MergerWorker NewWorker() => new(game!, launcher, server, logger);

    private async Task<bool> RunAsync(RelayGameView g, RelaySeatView seat, MergerWorker? worker, CancellationToken stop)
    {
        string? token = null;
        try
        {
            var watch = Stopwatch.StartNew();
            var before = captures.Latest(g.Instance, seat.Id);
            var warm = worker?.Ready == true;
            worker ??= NewWorker();
            logger.LogInformation("Merger taking seat {Seat:x8} in {Game}, warm={Warm}", seat.Id, g.Instance, warm);
            token = lobby.BeginMerge(seat.Account!, g.Instance, seat.Id);
            var player = lobby.Authenticate("Bearer " + token);
            var code = await worker.Assign(g.Instance, token, player.DisplayName, timeout,
                () => hub.WorkerStatus(g.Instance, seat.Id), stop);
            if (code is MergerWorker.Battle or MergerWorker.Decision)
            {
                hub.RequirePlayer(g.Instance, seat.Id, seat.Heard, code == MergerWorker.Battle);
                logger.LogInformation("Day change paused for the player in seat {Seat:x8} of {Game}", seat.Id, g.Instance);
                return true;
            }
            var after = captures.Latest(g.Instance, seat.Id);
            var saved = after is { Source: "merger" } && (before is null || after.Stored > before.Stored);
            if (code != 0)
            {
                logger.LogWarning("Merger exited with {Code} on seat {Seat:x8} in {Game} after {Seconds:F1}s", code, seat.Id, g.Instance, watch.Elapsed.TotalSeconds);
                return false;
            }
            logger.LogInformation("Merger finished seat {Seat:x8} in {Game} after {Seconds:F1}s, saved={Saved}", seat.Id, g.Instance, watch.Elapsed.TotalSeconds, saved);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Merger failed on seat {Seat:x8} in {Game}", seat.Id, g.Instance);
            return false;
        }
        finally
        {
            if (token != null) lobby.EndMerge(token);
            worker?.Dispose();
        }
    }
}
