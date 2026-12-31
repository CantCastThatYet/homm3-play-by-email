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
    private readonly string server = config["Merger:Server"] ?? (config["urls"] ?? "http://127.0.0.1:5080").Split(';')[0].TrimEnd('/');
    private readonly TimeSpan timeout = TimeSpan.FromSeconds(int.TryParse(config["Merger:TimeoutSeconds"], out var seconds) ? seconds : 900);
    private const int Concurrent = 2;
    private readonly SemaphoreSlim wake = new(0);
    private readonly Dictionary<(Guid, uint), (DateTimeOffset At, int Failures)> attempts = [];
    private readonly Dictionary<(Guid, uint), Task> running = [];

    /// <summary>
    /// Seats the merger should take: away, with their player's account to sign in as, done for the
    /// day (the latest capture is an End Turn of the game's current day, the latest day any seat
    /// was captured at), and either needed by the others (RelaySeatView.MustAct) or, for the first
    /// player, with the new day waiting to be taken and announced (DayWaiting). A seat whose player
    /// saw the frames before leaving did its part live.
    /// </summary>
    public static List<(RelayGameView Game, RelaySeatView Seat)> Pending(IEnumerable<RelayGameView> games, Func<Guid, uint, RelayCapture?> latest) =>
        games.Where(g => g.Started).SelectMany(g =>
        {
            var seats = g.Seats.Select(s => (Seat: s, Capture: latest(g.Instance, s.Id))).ToList();
            var today = seats.Where(x => x.Capture is not null).Select(x => (x.Capture!.Month, x.Capture.Week, x.Capture.Day)).DefaultIfEmpty().Max();
            var first = g.Seats.Count == 0 ? 0 : g.Seats.Min(s => s.Colour);
            return seats.Where(x => x.Seat.Away && x.Seat.Account is not null && (x.Seat.MustAct || x.Seat.DayWaiting && x.Seat.Colour == first) &&
                    x.Capture is { Kind: "completion" } c && (c.Month, c.Week, c.Day) == today)
                .Select(x => (g, x.Seat));
        }).ToList();

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (string.IsNullOrEmpty(game))
        {
            logger.LogInformation("No merger: set Merger:Game to a HotA folder with the patch to change days for players who have left");
            return;
        }
        hub.Changed += () => wake.Release();
        captures.Stored += () => wake.Release();
        while (!stop.IsCancellationRequested)
        {
            try { await wake.WaitAsync(TimeSpan.FromSeconds(60), stop); } catch (OperationCanceledException) { break; }
            foreach (var finished in running.Where(r => r.Value.IsCompleted).Select(r => r.Key).ToList()) running.Remove(finished);
            if (running.Count >= Concurrent) continue;
            var now = DateTimeOffset.UtcNow;
            var next = Pending(hub.Games(), captures.Latest).FirstOrDefault(p => !running.ContainsKey((p.Game.Instance, p.Seat.Id)) &&
                (!attempts.TryGetValue((p.Game.Instance, p.Seat.Id), out var a) || now - a.At > TimeSpan.FromMinutes(Math.Min(60, 2 << Math.Min(a.Failures, 5)))));
            if (next == default) continue;
            var key = (next.Game.Instance, next.Seat.Id);
            running[key] = Task.Run(async () =>
            {
                var ok = false;
                try { ok = await RunAsync(next.Game, next.Seat, stop); }
                catch (OperationCanceledException) { return; }
                catch (Exception error) { logger.LogError(error, "The merger failed on seat {Seat:x8} in {Game}", next.Seat.Id, next.Game.Name); }
                lock (attempts)
                {
                    if (ok) attempts.Remove(key);
                    else attempts[key] = (DateTimeOffset.UtcNow, attempts.GetValueOrDefault(key).Failures + 1);
                }
                // The chain may go on with another seat.
                wake.Release();
            }, stop);
            // Another seat may be due at once (the first player's announcement, needed by the one that changed the day).
            wake.Release();
        }
        try { await Task.WhenAll(running.Values); } catch (Exception) { }
    }

    private async Task<bool> RunAsync(RelayGameView g, RelaySeatView seat, CancellationToken stop)
    {
        var before = captures.Latest(g.Instance, seat.Id);
        var token = await lobby.IssueToken(seat.Account!);
        try
        {
            var player = lobby.Authenticate("Bearer " + token);
            var profile = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config["Lobby:Database"] ?? "data/lobby.db"))!, "merger", seat.Id.ToString("x8")));
            Directory.CreateDirectory(profile);
            // The patch's lobby client signs in with this (lobby_client.cpp: server, token and account
            // per line) and finds this server in HeroesPost.ini.
            await File.WriteAllTextAsync(Path.Combine(profile, "accounts.ini"), $"; Heroes Post merger sign-in; rewritten before every run.\n{server}\t{token}\t{player.DisplayName}\n", stop);
            await File.WriteAllTextAsync(Path.Combine(game!, "HeroesPost.ini"), $"; Heroes Post merger: the server this HotA changes days for.\nserver={server}\n", stop);
            var log = Path.Combine(game!, "HeroesPost.keeper.log");
            var exe = Path.Combine(game!, "h3hota HD.exe");
            var start = new ProcessStartInfo { WorkingDirectory = game, UseShellExecute = false };
            if (launcher.Length == 0) start.FileName = exe;
            else { start.FileName = launcher; start.ArgumentList.Add(exe); }
            start.Environment["HEROES_POST_PROFILE"] = profile;
            start.Environment["HEROESPOST_MERGE"] = g.Instance.ToString();
            logger.LogInformation("Merger taking seat {Seat:x8} '{Name}' in {Game}: {Waiting} frames waiting after its End Turn{Why}", seat.Id, seat.Name, g.Name,
                seat.Delivered - seat.Heard, seat.MustAct ? "" : ", a new day to open");
            var watch = Stopwatch.StartNew();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("HotA did not start.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(timeout);
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                if (stop.IsCancellationRequested) throw;
                logger.LogWarning("Merger on seat {Seat:x8} in {Game} did not finish within {Timeout}; killed", seat.Id, g.Name, timeout);
            }
            // The keeper log is shared by concurrent mergers: its "Merger:" lines of this run, by pid, would need a tag; the last lines do for now.
            var tail = File.Exists(log) ? string.Join(" | ", File.ReadLines(log).Where(l => l.Contains("Merger")).TakeLast(6)) : "(no keeper log)";
            var after = captures.Latest(g.Instance, seat.Id);
            var stored = after is { Source: "merger" } && (before is null || after.Stored > before.Stored);
            var ok = process.HasExited && process.ExitCode == 0;
            if (ok) logger.LogInformation("Merger done with seat {Seat:x8} in {Game} after {Seconds:F0} s, {Capture}: {Log}", seat.Id, g.Name, watch.Elapsed.TotalSeconds,
                stored ? $"saved at day {after!.Month}/{after.Week}/{after.Day}" : "capture unchanged", tail);
            else logger.LogWarning("Merger failed on seat {Seat:x8} in {Game} (exit {Code} after {Seconds:F0} s): {Log}",
                seat.Id, g.Name, process.HasExited ? process.ExitCode : -1, watch.Elapsed.TotalSeconds, tail);
            return ok;
        }
        finally { await lobby.RevokeToken(token); }
    }
}
