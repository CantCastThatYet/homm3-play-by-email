using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HeroesLobby.Contracts;

namespace HeroesLobby.Server.Relay;

/// <summary>A stored capture of one relay seat, the state a returning player resumes from.</summary>
public sealed record RelayCapture(string Path, string Kind, int Color, int Day, int Week, int Month,
    long Consumed, long Sent, string MapFile, string Source, DateTimeOffset Stored, string Sha256 = "");

/// <summary>
/// Latest captures per relay seat, uploaded by players' HotAs. Files live under
/// Relay:CaptureDirectory/&lt;game&gt;/&lt;seat&gt;/; the newest few are kept.
/// </summary>
public sealed class RelayCaptures(IConfiguration config, ILogger<RelayCaptures> logger)
{
    private const int Kept = 4;
    private readonly string root = Path.GetFullPath(config["Relay:CaptureDirectory"] ?? "data/relay-captures");
    private readonly ConcurrentDictionary<(Guid, uint), RelayCapture> latest = new();
    private readonly object gate = new();

    /// <summary>The seat's newest capture; after a restart, the newest file on disk.</summary>
    public RelayCapture? Latest(Guid game, uint seat)
    {
        if (latest.TryGetValue((game, seat), out var known)) return known;
        var folder = System.IO.Path.Combine(root, game.ToString("N"), seat.ToString("x8"));
        if (!Directory.Exists(folder)) return null;
        foreach (var path in Directory.GetFiles(folder, "*.hpcap").OrderDescending())
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                var capture = Inspect(bytes) with
                {
                    Path = path, Source = System.IO.Path.GetFileNameWithoutExtension(path).Split('-').Last(), Stored = File.GetLastWriteTimeUtc(path),
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes))
                };
                return latest.GetOrAdd((game, seat), capture);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or System.Text.Json.JsonException or KeyNotFoundException)
            { logger.LogWarning("Stored capture {Path} is unreadable: {Error}", path, error.Message); }
        }
        return null;
    }

    public bool CompletedToday(RelaySession session, uint seat)
    {
        var game = session.Info.Instance;
        if (Latest(game, seat) is not { Kind: "completion" } done) return false;
        return !session.Entities.Values.Any(s => !s.Group && Latest(game, s.Id) is { } capture &&
            (capture.Month, capture.Week, capture.Day).CompareTo((done.Month, done.Week, done.Day)) > 0);
    }

    /// <summary>Raised after a capture is stored.</summary>
    public event Action? Stored;

    /// <summary>Validates and stores a capture bundle. Refuses one older than the seat's latest.</summary>
    public RelayCapture Store(Guid game, uint seat, byte[] bundle, string source)
    {
        var capture = Inspect(bundle);
        lock (gate)
        {
            if (Directory.Exists(Path.Combine(root, ".archive", game.ToString("N"))))
                throw new LobbyError(409, "This game is archived.");
            if (Latest(game, seat) is { } current && capture.Consumed < current.Consumed)
                throw new LobbyError(409, $"This capture is older than the stored one ({capture.Consumed} < {current.Consumed} relay messages).");
            var folder = System.IO.Path.Combine(root, game.ToString("N"), seat.ToString("x8"));
            Directory.CreateDirectory(folder);
            var path = System.IO.Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{source}.hpcap");
            var temporary = path + ".pending";
            File.WriteAllBytes(temporary, bundle);
            File.Move(temporary, path);
            capture = capture with { Path = path, Source = source, Stored = DateTimeOffset.UtcNow, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bundle)) };
            latest[(game, seat)] = capture;
            foreach (var old in Directory.GetFiles(folder, "*.hpcap").OrderDescending().Skip(Kept))
                try { File.Delete(old); } catch (IOException) { }
            logger.LogInformation("Stored {Kind} capture of seat {Seat:x8} in {Game} from {Source}: day {Month}/{Week}/{Day}, relay {Consumed} in / {Sent} out",
                capture.Kind, seat, game, source, capture.Month, capture.Week, capture.Day, capture.Consumed, capture.Sent);
            Stored?.Invoke();
            return capture;
        }
    }

    internal void Archive(Guid game, Action archiveSession)
    {
        lock (gate)
        {
            var folder = Path.Combine(root, game.ToString("N"));
            var destination = Path.Combine(root, ".archive", game.ToString("N"));
            var move = Directory.Exists(folder);
            if (move)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Directory.Move(folder, destination);
            }
            try { archiveSession(); }
            catch
            {
                if (move) Directory.Move(destination, folder);
                throw;
            }
            foreach (var key in latest.Keys.Where(k => k.Item1 == game)) latest.TryRemove(key, out _);
        }
    }

    public static RelayCapture Inspect(byte[] bundle)
    {
        int color;
        using (var zip = new ZipArchive(new MemoryStream(bundle), ZipArchiveMode.Read))
        {
            var entry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("The capture has no manifest.");
            if (entry.Length > 1024 * 1024) throw new InvalidDataException("The capture manifest is too large.");
            using var stream = entry.Open();
            using var manifest = JsonDocument.Parse(stream);
            color = manifest.RootElement.GetProperty("local_player").GetInt32();
        }
        var data = NativeCaptureArchive.Read(new MemoryStream(bundle), color);
        using var document = JsonDocument.Parse(data.ManifestBytes);
        var m = document.RootElement;
        long Number(string name) => m.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : -1;
        var map = m.TryGetProperty("map_file", out var file) && file.ValueKind == JsonValueKind.String ? file.GetString()! : "";
        return new("", data.Kind == "completion" ? "completion" : "current", color, data.Day, data.Week, data.Month,
            Number("relay_consumed"), Number("relay_sent"), map, "", default);
    }
}

public static class RelayEndpoints
{
    /// <summary>The relay games in which the player holds a seat.</summary>
    public static List<RelayGameInfo> MyGames(string account, IEnumerable<RelayGameView> games, RelayCaptures captures) =>
        games.SelectMany(g => g.Seats.Where(s => s.Account == account).Select(s =>
        {
            var capture = captures.Latest(g.Instance, s.Id);
            var state = !g.Started ? "Lobby" : s.LiveOnly ? "LiveOnly" : s.Merging ? "Merging" : s.Away ? "Away" : "Playing";
            return new RelayGameInfo(g.Instance, g.Name, g.Started, s.Name, s.Id, state, g.LiveClients - g.Seats.Count(x => x.Merging), s.LiveOnly ? null : capture?.Kind, s.LiveOnly || capture is null ? null : $"{capture.Month}/{capture.Week}/{capture.Day}",
                g.Seats.Select(x => x.Name).ToArray(),
                g.Seats.Select(x => new RelaySeatInfo(x.Name, x.Away || x.Merging ? "Away" : "Online", x.AwaySince, x.RequiredAction)).ToList(), s.RequiredAction);
        })).ToList();

    public static void MapRelayEndpoints(this WebApplication app)
    {
        static PlayerInfo Who(HttpContext context, LobbyStore lobby) => lobby.Authenticate(context.Request.Headers.Authorization.ToString());
        // Who made the capture: the player's HotA, or the server's merger acting for the player.
        static string Source(HttpContext context, LobbyStore lobby, Guid id, RelaySeatView seat)
        {
            var grant = lobby.MergeFor(context.Request.Headers.Authorization.ToString());
            if (grant != null)
            {
                if (grant.Game != id || grant.Seat != seat.Id || seat.Prompt != null)
                    throw new LobbyError(403, "The merger cannot save this seat.");
                return "merger";
            }
            if (context.Request.Query["source"].ToString() is not ("" or "player"))
                throw new LobbyError(403, "Only the merger can file a merger capture.");
            return "player";
        }
        static (RelayGameView Game, RelaySeatView Seat) Mine(RelayHub hub, Guid id, PlayerInfo player)
        {
            var game = hub.Games().FirstOrDefault(g => g.Instance == id) ?? throw new LobbyError(404, "This game is no longer on the relay.");
            var seat = game.Seats.FirstOrDefault(s => s.Account == player.Id) ?? throw new LobbyError(403, "You have no seat in this game.");
            return (game, seat);
        }

        static void PlayerProgress(RelayHub hub, Guid id, RelaySeatView seat, RelayCapture capture)
        {
            if (capture.Source != "player") return;
            if (seat.LiveOnly) hub.SetLiveOnly(id, seat.Account!, false);
            if (seat.Prompt != null && capture.Kind == "current") hub.PlayerSaved(id, seat.Id, seat.Account!);
        }

        static async Task<byte[]> ReadCaptureBody(HttpContext context)
        {
            // Both full saves and binary differences can exceed the small JSON request limit.
            var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = NativeCaptureArchive.MaxBytes;
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            return body.ToArray();
        }

        app.MapGet("/api/relay", (RelayServer relay) => new RelayServerInfo(relay.Port));

        app.MapPost("/api/relay/games/{id:guid}/live-only", (Guid id, HttpContext context, LobbyStore lobby, RelayHub hub) =>
        {
            hub.SetLiveOnly(id, Who(context, lobby).Id, true);
            return Results.NoContent();
        }).RequireRateLimiting("writes");

        app.MapPost("/api/relay/games/{id:guid}/archive", (Guid id, HttpContext context, LobbyStore lobby, RelayHub hub, RelayCaptures captures) =>
        {
            hub.Archive(id, Who(context, lobby).Id, captures);
            return Results.NoContent();
        }).RequireRateLimiting("writes");

        app.MapGet("/api/relay/games", (HttpContext context, LobbyStore lobby, RelayHub hub, RelayCaptures captures) =>
            MyGames(Who(context, lobby).Id, hub.Games(), captures));

        app.MapPost("/api/relay/games/{id:guid}/captures", async (Guid id, HttpContext context, LobbyStore lobby, RelayHub hub, RelayCaptures captures) =>
        {
            var (_, seat) = Mine(hub, id, Who(context, lobby));
            var body = await ReadCaptureBody(context);
            try
            {
                var capture = captures.Store(id, seat.Id, body, Source(context, lobby, id, seat));
                PlayerProgress(hub, id, seat, capture);
                return Results.Ok(new { capture.Kind, capture.Consumed });
            }
            catch (InvalidDataException error) { throw new LobbyError(400, "Invalid capture: " + error.Message); }
        });

        // The same capture as a difference from the seat's latest one, which the client names by checksum.
        // 412 asks for the whole capture: the server has another latest one (a restart, another process).
        app.MapPost("/api/relay/games/{id:guid}/captures/delta", async (Guid id, HttpContext context, LobbyStore lobby, RelayHub hub, RelayCaptures captures) =>
        {
            var player = Who(context, lobby);
            var (_, seat) = Mine(hub, id, player);
            var body = await ReadCaptureBody(context);
            try
            {
                var delta = CaptureDelta.Read(body, NativeCaptureArchive.MaxBytes);
                var latest = captures.Latest(id, seat.Id);
                if (latest is null || latest.Sha256 != delta.BaseSha256)
                    throw new LobbyError(412, "The server has another capture of this seat; send the whole capture.");
                var capture = captures.Store(id, seat.Id, delta.Apply(File.ReadAllBytes(latest.Path)), Source(context, lobby, id, seat));
                PlayerProgress(hub, id, seat, capture);
                return Results.Ok(new { capture.Kind, capture.Consumed });
            }
            catch (InvalidDataException error) { throw new LobbyError(400, "Invalid capture difference: " + error.Message); }
        });

        // Describes the seat's latest capture, which the player's HotA resumes from.
        app.MapPost("/api/relay/games/{id:guid}/claim", (Guid id, HttpContext context, LobbyStore lobby, RelayHub hub, RelayCaptures captures) =>
        {
            var player = Who(context, lobby);
            var (game, seat) = Mine(hub, id, player);
            if (!game.Started) throw new LobbyError(409, "This game has not started.");
            if (seat.LiveOnly) throw new LobbyError(409, "Simultaneous turns ended. The old save cannot be continued.");
            if (!seat.Away) throw new LobbyError(409, "Your HotA is already connected to this game.");
            var capture = captures.Latest(id, seat.Id) ?? throw new LobbyError(404, "There is no saved position for your seat yet.");
            return new RelayClaim(id, game.Name, seat.Name, capture.Color, capture.Kind, capture.MapFile, seat.Id);
        });

        // The in-game Continue: serves everything the player's HotA needs to restart into its seat,
        // built from the latest capture (see ResumePackage).
        app.MapPost("/api/relay/games/{id:guid}/resume", (Guid id, HttpContext context, LobbyStore lobby, RelayHub hub, RelayCaptures captures) =>
        {
            var player = Who(context, lobby);
            var (game, seat) = Mine(hub, id, player);
            if (!game.Started) throw new LobbyError(409, "This game has not started.");
            if (seat.LiveOnly) throw new LobbyError(409, "Simultaneous turns ended. The old save cannot be continued.");
            if (!seat.Away) throw new LobbyError(409, "Your HotA is already connected to this game.");
            var capture = captures.Latest(id, seat.Id) ?? throw new LobbyError(404, "There is no saved position for your seat yet.");
            if (seat.Prompt != null && lobby.MergeFor(context.Request.Headers.Authorization.ToString()) != null)
                throw new LobbyError(409, "Only the player can answer the pending request.");
            NativeResumeImage image;
            try { using var file = File.OpenRead(capture.Path); image = NativeResumeImage.Build(file, capture.Color, relayRejoin: true); }
            catch (InvalidDataException error) { throw new LobbyError(409, "Your saved position cannot be resumed: " + error.Message); }
            if (image.Consumed < 0) throw new LobbyError(409, "Your saved position predates relay replay and cannot be resumed.");
            context.Response.Headers.CacheControl = "no-store";
            if (image.RestartBarrier)
                image = image with { Consumed = hub.BarrierReplayStart(id, seat.Id, image.Consumed) };
            return Results.Bytes(ResumePackage.Write(game.Name, seat.Name, seat.Id, image), "application/octet-stream");
        });

        app.MapGet("/api/relay/games/{id:guid}/capture", (Guid id, HttpContext context, LobbyStore lobby, RelayHub hub, RelayCaptures captures) =>
        {
            var (_, seat) = Mine(hub, id, Who(context, lobby));
            var capture = captures.Latest(id, seat.Id) ?? throw new LobbyError(404, "There is no saved position for your seat yet.");
            context.Response.Headers.CacheControl = "no-store";
            return Results.File(capture.Path, "application/octet-stream", "seat.hpcap");
        });
    }
}
