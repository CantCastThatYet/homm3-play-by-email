using System.Security.Cryptography;

namespace HeroesLobby.Server.Relay;

/// <summary>One connected game client. Frames are queued and written by the transport.</summary>
public interface IRelayPeer
{
    string Label { get; }
    void Post(byte[] frame);
}

// Opponent is the engine waiting for a battle result. A local prompt on the
// worker has no opponent. Only the owner may replay and answer either kind.
public sealed record PlayerPrompt(int ReplayFrom, bool Battle, uint? Opponent = null);

public sealed class RelayEntity
{
    public required uint Id { get; init; }
    public required bool Group { get; init; }
    public required IRelayPeer Owner { get; set; }
    public uint Flags { get; set; }
    public uint Parent { get; set; }
    /// <summary>The engine's player colour in this seat, from the header of its messages; the relay answers world transfers with it while the seat is away.</summary>
    public uint Colour { get; set; }
    public string Short { get; set; } = "";
    public string Long { get; set; } = "";
    public byte[] Data { get; set; } = [];
    public List<uint> Members { get; } = [];
    public List<uint> Subgroups { get; } = [];
    /// <summary>Game messages delivered to this player since it joined, in order. A resumed client replays from its captured count.</summary>
    public List<byte[]> Delivered { get; } = [];
    /// <summary>The seat's messages its current process accounts for: the index of its next message.</summary>
    public int Sent { get; set; }
    /// <summary>
    /// How many of Delivered the other players have heard the seat answer: frames posted to a live
    /// owner that was not catching up. A claiming process may work through only these during its
    /// catch-up, since its answers then are discarded; it holds later ones (the last End Turn of a
    /// day, which the ST head answers by starting the day change) until it has caught up.
    /// </summary>
    public int Heard { get; set; }
    public PlayerPrompt? Prompt { get; set; }
    public int Answered => Prompt is { } pending ? Math.Min(Heard, pending.ReplayFrom) : Heard;
    /// <summary>
    /// A process that claimed the seat from a capture first works through the relay's replay. On the
    /// way it repeats part of what the seat did after the capture, often not byte for byte (a world
    /// transfer is serialised anew), and announces itself (current player, simultaneous-turn state).
    /// The other players already have the real thing, and the announcements set them back (one made a
    /// live client believe it was the resumed player's turn in sequential play). So nothing the
    /// process sends is delivered until it reports CaughtUp, or until this time if it never does.
    /// </summary>
    public bool CatchingUp { get; set; }
    // The player's engine switched out of simultaneous play. Its old save no longer represents this seat.
    public bool LiveOnly { get; set; }
    public DateTimeOffset CatchUpUntil { get; set; }
    /// <summary>Lobby player who created this seat; null for clients without a ticket.</summary>
    public string? Account { get; set; }
    public DateTimeOffset? AwaySince { get; set; }
    /// <summary>Rises whenever a new process claims the seat; a live client may only resume the generation it holds.</summary>
    public uint Generation { get; set; }
    public const int DeliveredLimit = 200_000;
}

public sealed class RelaySession
{
    public required RelaySessionInfo Info { get; set; }
    public required IRelayPeer Host { get; set; }
    public List<IRelayPeer> Peers { get; } = [];
    public Dictionary<uint, RelayEntity> Entities { get; } = [];
    /// <summary>Set once the host transmits the started world; from then on departures hold their seats.</summary>
    public bool Started { get; set; }
    public RelayJournal? Journal { get; set; }
    public uint PlayerCount => (uint)Entities.Values.Count(e => !e.Group);
    public RelaySessionInfo Current => Info with { CurrentPlayers = PlayerCount };
}

/// <summary>
/// Authoritative DirectPlay session state. Each game client mirrors it and turns the
/// relay's change notifications into the DirectPlay system messages the engine expects.
/// All state is guarded by one lock; frames are only queued while holding it.
/// </summary>
/// <summary>Who a relay client is, from its Hello ticket.</summary>
public sealed record RelayAccount(string Id, string Name, Guid? MergeGame = null, uint? MergeSeat = null);

/// <summary>
/// Heard: how many of the Delivered frames a process of the player's has taken (RelayEntity.Heard).
/// Colour: the engine's player colour in the seat. MustAct: frames the seat has not heard need its
/// engine before the others can go on; DayWaiting: a new day it has not heard (RelayHub.Waiting).
/// </summary>
public sealed record RelaySeatView(uint Id, string Name, string? Account, bool Away, DateTimeOffset? AwaySince, int Delivered, int Sent,
    int Heard = 0, uint Colour = 0, bool MustAct = false, bool DayWaiting = false, bool LiveOnly = false, bool Merging = false, PlayerPrompt? Prompt = null)
{
    public string? RequiredAction => !Away || LiveOnly || Prompt is null ? null : Prompt.Battle ? "Battle" : "Decision";
}
public sealed record RelayGameView(Guid Instance, string Name, bool Started, int LiveClients, IReadOnlyList<RelaySeatView> Seats,
    uint MaxPlayers = 0, bool Password = false);

public sealed class RelayHub
{
    private readonly ILogger<RelayHub> logger;
    private readonly RelayState? state;

    public RelayHub(ILogger<RelayHub> logger, IConfiguration config, RelayState? state = null)
    {
        this.logger = logger; this.state = state;
        journalDirectory = config["Relay:JournalDirectory"];
        if (state is not null) sessions.AddRange(state.Load());
    }

    /// <summary>Resolves a Hello ticket; null for an unknown or missing ticket.</summary>
    public Func<string, RelayAccount?> Authenticate { get; set; } = _ => null;
    /// <summary>Whether the seat's player ended the turn before leaving (its latest capture is an End Turn); set by the host.</summary>
    public Func<RelaySession, uint, bool> SeatDone { get; set; } = (_, _) => false;
    private readonly Dictionary<IRelayPeer, RelayAccount> accounts = [];
    private readonly string? journalDirectory;
    private readonly object gate = new();
    private readonly List<RelaySession> sessions = [];
    private readonly Dictionary<IRelayPeer, RelaySession> membership = [];
    private readonly Dictionary<IRelayPeer, (RelayEntity Seat, int From, int? Sent)> claims = [];

    /// <summary>Raised under the hub lock when sessions or seats change; handlers may only schedule work.</summary>
    public event Action? Changed;

    public IReadOnlyList<RelaySessionInfo> Sessions() { lock (gate) return sessions.Select(s => s.Current).ToList(); }

    public RelayAccount? Account(IRelayPeer peer) { lock (gate) return accounts.GetValueOrDefault(peer); }

    public void Disconnected(IRelayPeer peer)
    {
        lock (gate)
        {
            var member = membership.TryGetValue(peer, out var session);
            Leave(peer); accounts.Remove(peer);
            if (!member) return;
            Save(session!);
            Changed?.Invoke();
        }
    }

    // Only started games are kept, and only while they are on the relay.
    private void Save(RelaySession session) { if (session.Started && sessions.Contains(session)) state?.Save(session); }

    // Only the connected player can retire their own simultaneous-turn save. A live
    // network reconnect uses Resume, which keeps the running engine and needs no save.
    public void SetLiveOnly(Guid game, string account, bool liveOnly)
    {
        lock (gate)
        {
            var session = sessions.FirstOrDefault(s => s.Info.Instance == game && s.Started)
                ?? throw new LobbyError(404, "Unknown started game.");
            var seat = session.Entities.Values.FirstOrDefault(s => !s.Group && s.Account == account && s.Owner is not AwaySeat && accounts.GetValueOrDefault(s.Owner)?.MergeGame == null)
                ?? throw new LobbyError(409, "You must be playing this seat.");
            if (seat.LiveOnly == liveOnly) return;
            seat.LiveOnly = liveOnly;
            Save(session);
            Changed?.Invoke();
        }
    }

    public void Archive(Guid game, string hostId, RelayCaptures captures)
    {
        lock (gate)
        {
            var session = sessions.SingleOrDefault(s => s.Info.Instance == game) ?? throw new LobbyError(404, "Unknown game.");
            if (!session.Entities.Values.Any(e => !e.Group && e.Owner == session.Host && e.Account == hostId))
                throw new LobbyError(403, "Only the host can archive a game.");
            if (!session.Started || session.Peers.Count != 0 || session.Entities.Values.Any(e => !e.Group && e.Owner is not AwaySeat))
                throw new LobbyError(409, "All players must leave the started game before archiving it.");
            Retire(session, captures);
        }
    }

    public int ArchiveInactive(DateTimeOffset cutoff, RelayCaptures captures)
    {
        lock (gate)
        {
            var inactive = sessions.Where(s => s.Started && s.Peers.Count == 0 && s.PlayerCount > 0 &&
                s.Entities.Values.Where(e => !e.Group).All(e => e.Owner is AwaySeat && e.AwaySince <= cutoff)).ToArray();
            foreach (var s in inactive) Retire(s, captures);
            return inactive.Length;
        }
    }

    private void Retire(RelaySession session, RelayCaptures captures)
    {
        var id = session.Info.Instance;
        captures.Archive(id, () => state?.Archive(id));
        session.Journal?.Dispose();
        sessions.Remove(session);
        logger.LogInformation("Archived inactive game {Id}", id);
        Changed?.Invoke();
    }

    // Session metadata is saved on membership changes. A recent capture can be ahead of
    // the last recorded Heard after a crash, but its own consumed frames are never new work.
    public void RestoreProgress(RelayCaptures captures)
    {
        lock (gate)
            foreach (var session in sessions)
                foreach (var seat in session.Entities.Values.Where(e => !e.Group))
                {
                    if (captures.Latest(session.Info.Instance, seat.Id) is { } save)
                        seat.Heard = RecoveredHeard(seat, save);
                    // A crash can leave a logged invitation ahead of the session file.
                    if (seat.Prompt == null)
                        for (var i = seat.Heard; i < seat.Delivered.Count; i++)
                        {
                            var frame = seat.Delivered[i];
                            if (frame.Length < 38 || BitConverter.ToUInt32(frame, 26) != GameMessage.BattleStart) continue;
                            seat.Prompt = new(i, true, BitConverter.ToUInt32(frame, 6));
                            break;
                        }
                }
    }

    public static int RecoveredHeard(RelayEntity seat, RelayCapture save)
    {
        var heard = (int)Math.Clamp(save.Consumed, seat.Heard, seat.Delivered.Count);
        if (save.Kind != "completion" || save.Consumed < 0 || seat.LiveOnly) return heard;
        // The per-seat log may have reached disk before the session metadata.
        // Two receipts from a later player prove this turn already reached the
        // successor. Replay the handoff silently, leaving the AI and day unseen.
        uint? receivedFrom = null;
        for (var i = (int)Math.Min(save.Consumed, seat.Delivered.Count); i < seat.Delivered.Count; i++)
        {
            var frame = seat.Delivered[i];
            if (frame.Length < 38) break;
            var id = BitConverter.ToUInt32(frame, 26);
            var color = BitConverter.ToUInt32(frame, 18);
            if (id is GameMessage.BattleStart or GameMessage.CurrentPlayer ||
                (id == GameMessage.LoadGame && color > seat.Colour)) break;
            if (color <= seat.Colour || color >= 8) continue;
            var from = BitConverter.ToUInt32(frame, 6);
            if (id == GameMessage.LoadReceived) receivedFrom = from;
            if (id == GameMessage.LoadReceipt && receivedFrom == from) return Math.Max(heard, i + 1);
        }
        return heard;
    }

    public long BarrierReplayStart(Guid game, uint seatId, long consumed)
    {
        lock (gate)
        {
            var seat = sessions.Find(s => s.Info.Instance == game)?.Entities.GetValueOrDefault(seatId);
            return seat == null ? consumed : BarrierReplayStart(seat, consumed);
        }
    }

    // If the first player ended last, its save already includes every Done but
    // not the End Turn call's tail. Redeliver the final real Done to enter that
    // tail. The relay suppresses the repeated handoff up to the usual Heard
    // boundary. Never rewind across a world, a move or a battle.
    public static long BarrierReplayStart(RelayEntity seat, long consumed)
    {
        if (consumed <= 0 || consumed > seat.Delivered.Count || consumed > seat.Heard) return consumed;
        for (var i = (int)consumed - 1; i >= 0; i--)
        {
            var frame = seat.Delivered[i];
            if (frame.Length < 38) break;
            var id = BitConverter.ToUInt32(frame, 26);
            if (id == 0x8A4) continue; // presence
            if (id != GameMessage.Simultaneous || frame.Length < 46) break;
            var code = BitConverter.ToUInt32(frame, 42);
            if (code == GameMessage.Done && frame.Length == 50 && BitConverter.ToUInt32(frame, 18) > seat.Colour)
                return i;
            if (code != 0xD) break;
        }
        return consumed;
    }

    public IReadOnlyList<RelayGameView> Games()
    {
        lock (gate)
            return sessions.Select(s => new RelayGameView(s.Info.Instance, s.Info.Name, s.Started, s.Peers.Count,
                s.Entities.Values.Where(e => !e.Group).Select(e =>
                {
                    var (mustAct, dayWaiting) = Waiting(e, first: !s.Entities.Values.Any(other => !other.Group && other.Colour < e.Colour));
                    return new RelaySeatView(e.Id, e.Short, e.Account, e.Owner is AwaySeat, e.AwaySince, e.Delivered.Count, e.Sent, e.Heard, e.Colour, mustAct, dayWaiting, e.LiveOnly, accounts.GetValueOrDefault(e.Owner)?.MergeGame != null,
                        e.Prompt);
                }).ToList(),
                s.Info.MaxPlayers, s.Info.Password.Length > 0)).ToList();
    }

    /// <summary>
    /// What the frames the seat has not heard ask of it. HD's simultaneous turns move along the
    /// colour chain. MustAct: a world from a lower colour is the predecessor's turn, which this
    /// seat merges and passes on (the last seat runs the AI and the new day on it), and a "done"
    /// (0x1001) from a higher colour asks the first seat to start that chain once done. The
    /// others cannot go on without it. DayWaiting: a world from a higher colour is the new day,
    /// which the player's own HotA takes on its return, AI turns replayed; the first player's
    /// HotA also announces the day to the others, who need that to start theirs.
    /// </summary>
    public static (bool MustAct, bool DayWaiting) Waiting(RelayEntity seat, bool first = true)
    {
        bool mustAct = false, dayWaiting = false;
        for (var i = Math.Max(0, seat.Heard); i < seat.Delivered.Count; i++)
        {
            var frame = seat.Delivered[i];
            // Deliver frame: u32 length, u16 type, u32 from, u32 to, u32 blob length, then the engine message (sender colour, id at +8, code at +0x18).
            // A worker needs a complete transfer. A periodic rescan can land between
            // LoadGame and LoadEnd, or a seat may have left mid-transfer.
            if (frame.Length < 38) continue;
            var sender = BitConverter.ToUInt32(frame, 18); var id = BitConverter.ToUInt32(frame, 26);
            if (id == GameMessage.LoadEnd && sender < seat.Colour) mustAct = true;
            if (first && id == GameMessage.Simultaneous && frame.Length >= 46 && BitConverter.ToUInt32(frame, 42) == GameMessage.Done && sender > seat.Colour) mustAct = true;
            if (id == GameMessage.LoadEnd && sender > seat.Colour) dayWaiting = true;
        }
        return (mustAct, dayWaiting);
    }
    public static bool MustAct(RelayEntity seat) => Waiting(seat).MustAct;

    // The sending engine must stay alive while the human fights. A worker
    // holding the defender's seat must instead release it immediately.
    internal WorkerState WorkerStatus(Guid game, uint seat)
    {
        lock (gate)
        {
            var session = sessions.Find(s => s.Info.Instance == game);
            if (session == null || !session.Entities.TryGetValue(seat, out var entity) || entity.Prompt != null)
                return WorkerState.Release;
            return session.Entities.Values.Any(e => e.Prompt?.Opponent == seat) ? WorkerState.Waiting : WorkerState.Running;
        }
    }

    public void RequirePlayer(Guid game, uint seat, int replayFrom, bool battle)
    {
        lock (gate)
        {
            var session = sessions.Find(s => s.Info.Instance == game);
            if (session == null || !session.Entities.TryGetValue(seat, out var entity) || entity.Prompt != null) return;
            entity.Prompt = new(Math.Clamp(replayFrom, 0, entity.Delivered.Count), battle);
            Save(session);
            Changed?.Invoke();
        }
    }

    // A new playable capture confirms that an owner passed a local prompt.
    public void PlayerSaved(Guid game, uint seat, string account)
    {
        lock (gate)
        {
            var session = sessions.Find(s => s.Info.Instance == game);
            if (session == null || !session.Entities.TryGetValue(seat, out var entity) ||
                entity.Prompt is not { Opponent: null } || entity.Account != account ||
                accounts.GetValueOrDefault(entity.Owner) is not { MergeGame: null }) return;
            entity.Prompt = null;
            Save(session);
            Changed?.Invoke();
        }
    }

    public void Handle(IRelayPeer peer, byte[] frame)
    {
        var type = (ushort)(frame[0] | frame[1] << 8);
        var r = new FrameReader(frame, 2);
        lock (gate)
        {
            membership.TryGetValue(peer, out var before);
            Dispatch(peer, type, r);
            if (type is RelayProtocol.Hello or RelayProtocol.Enum or RelayProtocol.Send or RelayProtocol.Chat) return;
            // Seats, names, groups and data of a started game are kept on disk.
            if (before is not null) Save(before);
            if (membership.TryGetValue(peer, out var after) && after != before) Save(after);
            if (type is RelayProtocol.Open or RelayProtocol.Rejoin or RelayProtocol.Resume or RelayProtocol.CreatePlayer or RelayProtocol.DestroyPlayer
                or RelayProtocol.SetName or RelayProtocol.SetSession or RelayProtocol.Close) Changed?.Invoke();
        }
    }

    private void Dispatch(IRelayPeer peer, ushort type, FrameReader r)
    {
        switch (type)
        {
            case RelayProtocol.Hello:
                var version = r.U32(); var ticket = r.Str(); var name = r.Str();
                var account = ticket.Length == 0 ? null : Authenticate(ticket);
                if (account is not null) accounts[peer] = account;
                else if (ticket.Length != 0) logger.LogWarning("Relay client {Peer} presented an unknown ticket", peer.Label);
                logger.LogInformation("Relay client {Peer} connected as {Name} ({Account}), protocol {Version}", peer.Label, name, account?.Name ?? "no account", version);
                return;
            case RelayProtocol.Enum: EnumSessions(peer, r); return;
            case RelayProtocol.Open: Open(peer, r); return;
            case RelayProtocol.Rejoin: Rejoin(peer, r); return;
            case RelayProtocol.Resume: Resume(peer, r); return;
            case RelayProtocol.CaughtUp:
                // Clients that hold back unheard frames during catch-up say from where; their
                // engine takes the rest after this, so its answers to them are delivered.
                var held = r.Remaining >= 4;
                if (Member(peer, out var current))
                    foreach (var seat in current.Entities.Values.Where(e => !e.Group && e.Owner == peer && e.CatchingUp))
                    {
                        seat.CatchingUp = false;
                        if (held) seat.Heard = seat.Delivered.Count;
                        logger.LogInformation("Relay seat {Id:x8} '{Seat}' in {Session} has caught up; its messages are new from here", seat.Id, seat.Short, current.Info.Name);
                    }
                return;
            case RelayProtocol.CreatePlayer: CreateEntity(peer, r, group: false); return;
            case RelayProtocol.CreateGroup: CreateEntity(peer, r, group: true); return;
            case RelayProtocol.DestroyPlayer:
            case RelayProtocol.DestroyGroup: Destroy(peer, r); return;
            case RelayProtocol.Send: Send(peer, r); return;
            case RelayProtocol.Chat: Chat(peer, r); return;
            case RelayProtocol.SetName: SetName(peer, r); return;
            case RelayProtocol.SetData: SetData(peer, r); return;
            case RelayProtocol.SetSession: SetSession(peer, r); return;
            case RelayProtocol.GroupMember: GroupMember(peer, r); return;
            case RelayProtocol.GroupInGroup: GroupInGroup(peer, r); return;
            case RelayProtocol.Close:
                var request = r.U32(); Leave(peer); Reply(peer, request, RelayProtocol.Ok); return;
            default:
                logger.LogWarning("Relay client {Peer} sent unknown frame {Type}", peer.Label, type); return;
        }
    }

    private static void Reply(IRelayPeer peer, uint request, uint result, Action<FrameWriter>? body = null)
    {
        var w = new FrameWriter(RelayProtocol.Reply).U32(request).U32(result);
        body?.Invoke(w);
        peer.Post(w.Finish());
    }
    private static void Others(RelaySession session, IRelayPeer except, byte[] frame)
    {
        foreach (var other in session.Peers) if (other != except) other.Post(frame);
    }

    private void EnumSessions(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var application = r.Guid();
        var assigned = accounts.GetValueOrDefault(peer)?.MergeGame;
        var visible = sessions.Where(s => (assigned is null || s.Info.Instance == assigned) &&
            (application == Guid.Empty || s.Info.Application == Guid.Empty || s.Info.Application == application)).ToList();
        Reply(peer, request, RelayProtocol.Ok, w =>
        {
            w.U32((uint)visible.Count);
            foreach (var s in visible)
            {
                var info = s.Current;
                if (info.Password.Length != 0) info = info with { Flags = info.Flags | RelayProtocol.SessionPasswordRequired };
                info.Write(w);
            }
        });
    }

    private void Open(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var mode = r.U32(); var info = RelaySessionInfo.Read(r);
        if (!r.Ok) { Reply(peer, request, RelayProtocol.ErrInvalidParams); return; }
        if (membership.ContainsKey(peer)) { Reply(peer, request, RelayProtocol.ErrAccessDenied); return; }
        RelaySession session;
        if (accounts.GetValueOrDefault(peer)?.MergeGame != null) { Reply(peer, request, RelayProtocol.ErrAccessDenied); return; }
        if (mode == RelayProtocol.OpenCreate)
        {
            session = new() { Info = info with { Instance = info.Instance == Guid.Empty ? Guid.NewGuid() : info.Instance }, Host = peer };
            if (sessions.Any(s => s.Info.Instance == session.Info.Instance)) { Reply(peer, request, RelayProtocol.ErrAccessDenied); return; }
            sessions.Add(session);
            if (journalDirectory is not null) session.Journal = RelayJournal.Open(journalDirectory, session.Info);
            logger.LogInformation("Relay session {Name} created by {Peer}", info.Name, peer.Label);
        }
        else
        {
            session = sessions.FirstOrDefault(s => s.Info.Instance == info.Instance)!;
            if (session is null) { Reply(peer, request, RelayProtocol.ErrNoSessions); return; }
            if (session.Info.Password.Length != 0 && session.Info.Password != info.Password) { Reply(peer, request, RelayProtocol.ErrInvalidPassword); return; }
            if ((session.Info.Flags & (RelayProtocol.SessionJoinDisabled | RelayProtocol.SessionNewPlayersDisabled)) != 0 ||
                session.Info.MaxPlayers != 0 && session.PlayerCount >= session.Info.MaxPlayers)
            { Reply(peer, request, RelayProtocol.ErrCantCreatePlayer); return; }
            logger.LogInformation("Relay client {Peer} joined session {Name}", peer.Label, session.Info.Name);
        }
        session.Peers.Add(peer); membership[peer] = session;
        Reply(peer, request, RelayProtocol.Ok, w => Snapshot(session, w));
    }

    private static void Snapshot(RelaySession session, FrameWriter w)
    {
        session.Current.Write(w);
        w.U32((uint)session.Entities.Count);
        foreach (var e in session.Entities.Values)
        {
            w.U32(e.Id).U32(e.Group ? 1u : 0u).U32(e.Flags).U32(e.Parent).Str(e.Short).Str(e.Long).Blob(e.Data).U32((uint)e.Members.Count);
            foreach (var m in e.Members) w.U32(m);
        }
    }

    /// <summary>
    /// A resumed client joins a started game in place of a held seat. Its next CreatePlayer
    /// takes that seat's identity, so the other clients' engines see the same player return.
    /// </summary>
    private void Rejoin(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var name = r.Str(); var seat = r.Str(); var from = r.U32();
        if (!r.Ok || name.Length == 0 || seat.Length == 0) { Reply(peer, request, RelayProtocol.ErrInvalidParams); return; }
        int? sent = r.Remaining >= 4 ? (int)r.U32() : null;
        // Newer clients also name the seat by id: two players may share a name.
        uint? seatId = r.Remaining >= 4 ? r.U32() : null;
        if (membership.ContainsKey(peer)) { Reply(peer, request, RelayProtocol.ErrAccessDenied); return; }
        // New clients send the exact instance. Names are not unique, and the host seat is always 1.
        var exact = r.Remaining > 0 ? r.Str() : "";
        if (!r.Ok || exact.Length > 0 && !Guid.TryParseExact(exact, "D", out _)) { Reply(peer, request, RelayProtocol.ErrInvalidParams); return; }
        var instance = exact.Length == 0 ? (Guid?)null : Guid.Parse(exact);
        var held = sessions.Where(s => s.Started && (instance.HasValue ? s.Info.Instance == instance : s.Info.Name.StartsWith(name, StringComparison.Ordinal)))
            .SelectMany(s => s.Entities.Values.Where(e => !e.Group && e.Owner is AwaySeat &&
                (seatId is { } id ? e.Id == id : string.Equals(e.Short, seat, StringComparison.OrdinalIgnoreCase))).Select(e => (s, e)))
            .ToList();
        if (held.Count != 1) { logger.LogWarning("Relay client {Peer} cannot rejoin {Name} as {Seat}: {Count} held seats match", peer.Label, name, seat, held.Count); Reply(peer, request, RelayProtocol.ErrNoSessions); return; }
        var (session, entity) = held[0];
        var account = accounts.GetValueOrDefault(peer);
        if (entity.LiveOnly || entity.Account is not null && account?.Id != entity.Account ||
            account?.MergeGame is { } job && (job != session.Info.Instance || account.MergeSeat != entity.Id || entity.Prompt != null))
        { logger.LogWarning("Relay client {Peer} ({Account}) may not take seat {Seat}", peer.Label, account?.Name ?? "no account", seat); Reply(peer, request, RelayProtocol.ErrAccessDenied); return; }
        if (sent < entity.Sent)
            logger.LogInformation("Relay client {Peer} resumes seat {Seat} from a capture that had sent {Sent} of the seat's {Total} messages; it will catch up before its messages are delivered", peer.Label, seat, sent, entity.Sent);
        if (from > entity.Delivered.Count) { logger.LogWarning("Relay client {Peer} resumes seat {Seat} at message {From} but only {Count} were delivered", peer.Label, seat, from, entity.Delivered.Count); Reply(peer, request, RelayProtocol.ErrInvalidParams); return; }
        session.Peers.Add(peer); membership[peer] = session; claims[peer] = (entity, (int)from, sent);
        logger.LogInformation("Relay client {Peer} rejoins {Session} for seat {Id:x8} '{Seat}'", peer.Label, session.Info.Name, entity.Id, entity.Short);
        Reply(peer, request, RelayProtocol.Ok, w => Snapshot(session, w));
    }

    /// <summary>
    /// A live client whose connection dropped takes its seat back. Its engine is intact, so the
    /// relay replays only the frames the client missed and reports how many of the seat's
    /// messages it has, and the client resends the rest. A seat claimed by a newer process
    /// (a higher generation) stays with that process.
    /// </summary>
    private void Resume(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var instance = r.Guid(); var id = r.U32(); var generation = r.U32(); var received = r.U32(); var sent = r.U32();
        if (!r.Ok) { Reply(peer, request, RelayProtocol.ErrInvalidParams); return; }
        if (membership.ContainsKey(peer)) { Reply(peer, request, RelayProtocol.ErrAccessDenied); return; }
        var session = sessions.FirstOrDefault(s => s.Info.Instance == instance);
        if (session is not { Started: true } || !session.Entities.TryGetValue(id, out var seat) || seat.Group)
        { logger.LogWarning("Relay client {Peer} cannot resume seat {Seat:x8}: no such started game", peer.Label, id); Reply(peer, request, RelayProtocol.ErrNoSessions); return; }
        var account = accounts.GetValueOrDefault(peer);
        if (seat.Account is not null && account?.Id != seat.Account || generation != seat.Generation ||
            account?.MergeGame is { } job && (job != instance || account.MergeSeat != id || seat.Prompt != null))
        {
            logger.LogWarning("Relay client {Peer} ({Account}) may not resume seat '{Seat}' generation {Generation} (now {Current})", peer.Label, account?.Name ?? "no account", seat.Short, generation, seat.Generation);
            Reply(peer, request, RelayProtocol.ErrAccessDenied); return;
        }
        if (received > seat.Delivered.Count)
        { logger.LogWarning("Relay client {Peer} resumes seat '{Seat}' having received {Received} of {Count} frames", peer.Label, seat.Short, received, seat.Delivered.Count); Reply(peer, request, RelayProtocol.ErrInvalidParams); return; }
        // The relay may not have noticed the old connection die yet: the seat moves either way.
        var previous = seat.Owner;
        if (previous is not AwaySeat) { membership.Remove(previous); session.Peers.Remove(previous); claims.Remove(previous); }
        foreach (var entity in session.Entities.Values.Where(e => e.Owner == previous)) { entity.Owner = peer; if (!entity.Group) entity.AwaySince = null; }
        if (session.Host == previous) session.Host = peer;
        session.Peers.Add(peer); membership[peer] = session;
        if (sent < seat.Sent) logger.LogWarning("Relay client {Peer} resumes seat '{Seat}' with {Sent} sent messages; the relay has {Count}", peer.Label, seat.Short, sent, seat.Sent);
        logger.LogInformation("Relay client {Peer} resumed seat {Id:x8} '{Seat}' in {Session}; replaying {From}..{Count}, it resends from {Sent}",
            peer.Label, seat.Id, seat.Short, session.Info.Name, received, seat.Delivered.Count, seat.Sent);
        Reply(peer, request, RelayProtocol.Ok, w => w.U32((uint)seat.Sent));
        foreach (var frame in seat.Delivered.Skip((int)received)) peer.Post(frame);
        if (!seat.CatchingUp) seat.Heard = seat.Delivered.Count;
    }

    private bool Member(IRelayPeer peer, out RelaySession session) => membership.TryGetValue(peer, out session!);


    private static uint NewId(RelaySession session)
    {
        while (true)
        {
            var id = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)) | 0x100;
            if (!session.Entities.ContainsKey(id)) return id;
        }
    }

    private void CreateEntity(IRelayPeer peer, FrameReader r, bool group)
    {
        var request = r.U32();
        var parent = group ? r.U32() : 0;
        var flags = r.U32(); var shortName = r.Str(); var longName = r.Str(); var data = r.Blob();
        if (!r.Ok) { Reply(peer, request, RelayProtocol.ErrInvalidParams); return; }
        if (!Member(peer, out var session)) { Reply(peer, request, RelayProtocol.ErrAccessDenied); return; }
        if (parent != 0 && !(session.Entities.TryGetValue(parent, out var p) && p.Group)) { Reply(peer, request, RelayProtocol.ErrInvalidGroup); return; }
        if (!group && claims.Remove(peer, out var claim))
        {
            var seat = claim.Seat;
            if (seat.Owner is not AwaySeat || !session.Entities.ContainsKey(seat.Id) ||
                seat.Prompt != null && accounts.GetValueOrDefault(peer)?.MergeGame != null) { Reply(peer, request, RelayProtocol.ErrCantCreatePlayer); return; }
            if (session.Host == seat.Owner) session.Host = peer;
            seat.Owner = peer; seat.AwaySince = null; seat.Generation++;
            // The new process counts the seat's messages from its capture.
            if (claim.Sent is { } sent) { seat.Sent = sent; state?.Sent(session, seat); }
            seat.CatchingUp = true; seat.CatchUpUntil = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3);
            // Replayed frames the seat's answers were heard for come first; the rest are new to the game.
            var replay = Math.Max(0, seat.Delivered.Count - claim.From);
            var heard = Math.Clamp(seat.Answered - claim.From, 0, replay);
            Reply(peer, request, RelayProtocol.Ok, w => w.U32(seat.Id).U32(seat.Generation).U32((uint)replay).U32((uint)heard));
            logger.LogInformation("Relay seat {Id:x8} '{Name}' in {Session} reclaimed by {Peer}; replaying messages {From}..{Count}, answered up to {Heard}",
                seat.Id, seat.Short, session.Info.Name, peer.Label, claim.From, seat.Delivered.Count, seat.Answered);
            foreach (var frame in seat.Delivered.Skip(claim.From)) peer.Post(frame);
            return;
        }
        if (accounts.GetValueOrDefault(peer)?.MergeGame != null) { Reply(peer, request, RelayProtocol.ErrAccessDenied); return; }
        uint id;
        if (!group && (flags & RelayProtocol.PlayerServer) != 0)
        {
            if (session.Host != peer || session.Entities.ContainsKey(RelayProtocol.ServerPlayerId)) { Reply(peer, request, RelayProtocol.ErrCantCreatePlayer); return; }
            id = RelayProtocol.ServerPlayerId;
        }
        else
        {
            if (!group && session.Info.MaxPlayers != 0 && session.PlayerCount >= session.Info.MaxPlayers) { Reply(peer, request, RelayProtocol.ErrCantCreatePlayer); return; }
            id = NewId(session);
        }
        var entity = new RelayEntity { Id = id, Group = group, Owner = peer, Flags = flags, Parent = parent, Short = shortName, Long = longName, Data = data,
            Account = group || accounts.GetValueOrDefault(peer) is not { } owner ? null : owner.Id };
        session.Entities[id] = entity;
        if (parent != 0) session.Entities[parent].Subgroups.Add(id);
        Reply(peer, request, RelayProtocol.Ok, w => w.U32(id).U32(0));
        Others(session, peer, new FrameWriter(RelayProtocol.Created).U32(id).U32(group ? 1u : 0u).U32(flags).U32(parent)
            .Str(shortName).Str(longName).Blob(data).U32(session.PlayerCount).Finish());
        logger.LogInformation("Relay {Kind} {Id:x8} '{Name}' created in {Session} by {Peer}", group ? "group" : "player", id, shortName, session.Info.Name, peer.Label);
    }

    private void Destroy(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var id = r.U32();
        if (!Member(peer, out var session) || !session.Entities.TryGetValue(id, out var entity)) { Reply(peer, request, RelayProtocol.ErrInvalidPlayer); return; }
        if (entity.Owner != peer && !entity.Group) { Reply(peer, request, RelayProtocol.ErrAccessDenied); return; }
        // A started game keeps the seat: the departing client becomes away instead of a removed player.
        if (session.Started && !entity.Group) { Hold(session, peer, entity); Reply(peer, request, RelayProtocol.Ok); return; }
        Remove(session, entity, peer);
        Reply(peer, request, RelayProtocol.Ok);
    }

    private void Remove(RelaySession session, RelayEntity entity, IRelayPeer? origin)
    {
        foreach (var child in entity.Subgroups.ToList()) if (session.Entities.TryGetValue(child, out var c)) Remove(session, c, origin);
        session.Entities.Remove(entity.Id);
        foreach (var other in session.Entities.Values) { other.Members.Remove(entity.Id); other.Subgroups.Remove(entity.Id); }
        var frame = new FrameWriter(RelayProtocol.Destroyed).U32(entity.Id).U32(session.PlayerCount).Finish();
        foreach (var other in session.Peers) if (other != origin) other.Post(frame);
        logger.LogInformation("Relay {Kind} {Id:x8} removed from {Session}", entity.Group ? "group" : "player", entity.Id, session.Info.Name);
    }

    /// <summary>DirectPlay delivery: to all players except the sender, one player, or a group's member players.</summary>
    private List<RelayEntity> Recipients(RelaySession session, uint from, uint to)
    {
        if (to == 0) return session.Entities.Values.Where(e => !e.Group && e.Id != from).ToList();
        if (!session.Entities.TryGetValue(to, out var target)) return [];
        if (!target.Group) return [target];
        return target.Members.Where(m => m != from).Select(m => session.Entities.GetValueOrDefault(m)).OfType<RelayEntity>().Where(e => !e.Group).ToList();
    }

    private void Send(IRelayPeer peer, FrameReader r)
    {
        var from = r.U32(); var to = r.U32(); r.U32(); var data = r.Blob();
        if (!r.Ok || !Member(peer, out var session) || !session.Entities.TryGetValue(from, out var sender) || sender.Owner != peer) return;
        // A battle can arrive after a worker claims a seat. Until it exits,
        // it cannot act, save or return a result for the owner.
        if (sender.Prompt != null && accounts.GetValueOrDefault(peer)?.MergeGame != null) return;
        var message = GameMessage.Parse(data);
        sender.Sent++;
        if (data.Length >= 4) sender.Colour = BitConverter.ToUInt32(data, 0);
        if (sender.CatchingUp && DateTimeOffset.UtcNow > sender.CatchUpUntil)
        {
            sender.CatchingUp = false;
            logger.LogWarning("Relay seat {From:x8} in {Session} never reported catching up; delivering its messages again", from, session.Info.Name);
        }
        if (sender.CatchingUp)
        {
            state?.Sent(session, sender);
            logger.LogInformation("Game {Session} {From:x8} {Message} while catching up; not delivered", session.Info.Name, from, message);
            return;
        }
        if (!session.Started && message.Id == GameMessage.LoadGame)
        {
            session.Started = true;
            state?.Begin(session);
            Changed?.Invoke();
            logger.LogInformation("Relay session {Name} started; departures now hold seats", session.Info.Name);
        }
        else state?.Sent(session, sender);
        Deliver(session, sender, to, data, message);
        if (message.Id == GameMessage.Simultaneous && message.Code == GameMessage.Done) Changed?.Invoke();
    }

    private void Deliver(RelaySession session, RelayEntity sender, uint to, byte[] data, GameMessage message)
    {
        var from = sender.Id;
        var recipients = Recipients(session, from, to);
        // The invitation and the human's response use the same message id.
        // Keep the invitation pending across disconnects until the response,
        // even if the client already consumed the frame before closing.
        var battle = session.Started && message.Id == GameMessage.BattleStart && to != 0 &&
            session.Entities.TryGetValue(to, out var target) && !target.Group && recipients.Count == 1;
        var reply = battle && sender.Prompt?.Opponent == to;
        // A local decision can also finish by forwarding the merged world.
        // Waiting for a new save here would block the first seat from opening the day.
        var forwarded = message.Id == GameMessage.LoadEnd && sender.Prompt is { Opponent: null } &&
            accounts.GetValueOrDefault(sender.Owner) is { MergeGame: null };
        if (reply || forwarded) sender.Prompt = null;
        session.Journal?.Record(from, to, data);
        if (message.Traced) logger.LogInformation("Game {Session} {From:x8}->{To:x8} {Message} to {Count}", session.Info.Name, from, to, message, recipients.Count);
        else logger.LogDebug("Game {Session} {From:x8}->{To:x8} {Message}", session.Info.Name, from, to, message);
        foreach (var recipient in recipients)
        {
            var frame = new FrameWriter(RelayProtocol.Deliver).U32(from).U32(recipient.Id).Blob(data).Finish();
            if (recipient.Delivered.Count < RelayEntity.DeliveredLimit) { recipient.Delivered.Add(frame); state?.Delivered(session, recipient, frame); }
            if (battle && !reply)
                recipient.Prompt ??= new(Math.Max(0, recipient.Delivered.Count - 1), true, from);
            if (recipient.Prompt != null && accounts.GetValueOrDefault(recipient.Owner)?.MergeGame != null) continue;
            if (recipient.Owner is not AwaySeat && !recipient.CatchingUp) recipient.Heard = recipient.Delivered.Count;
            recipient.Owner.Post(frame);
            if (recipient.Owner is AwaySeat) ForAwaySeat(session, recipient, sender, message);
        }
        if (battle || forwarded) { Save(session); Changed?.Invoke(); }
    }

    /// <summary>
    /// What an away seat's engine would answer at once, so that the others are not left waiting
    /// for it. The rest waits in the seat's log for the merger or the player's return.
    /// </summary>
    private void ForAwaySeat(RelaySession session, RelayEntity seat, RelayEntity sender, GameMessage message)
    {
        static byte[] U32(uint value) => BitConverter.GetBytes(value);
        if (message.Id == GameMessage.LoadEnd)
        {
            // The engine sending a world waits for each player's two receipts and gives up after a
            // while ("Error sending data").
            foreach (var id in new[] { GameMessage.LoadReceived, GameMessage.LoadReceipt })
            {
                byte[] data = [.. U32(seat.Colour), .. U32(seat.Id), .. U32(id), .. U32(0x14), .. new byte[4]];
                Deliver(session, seat, sender.Id, data, GameMessage.Parse(data));
            }
            logger.LogInformation("Game {Session} {Seat:x8} is away; the relay acknowledged the world from {From:x8} for it", session.Info.Name, seat.Id, sender.Id);
            // A world for an away seat may be the merger's business (MergerService).
            Changed?.Invoke();
        }
        else if (message.Id == GameMessage.Simultaneous && message.Code == GameMessage.Ready && !seat.LiveOnly && seat.Prompt == null && SeatDone(session, seat.Id))
        {
            // HD's simultaneous turns: a player who is done asks the next in the chain whether it is
            // ready for the world (0x1002) and sends it on the answer (0x1003). A seat whose player
            // ended the turn and left is ready: the world goes into its log.
            // Header: colour, id, message, size, one unused word; then the word count, the code, the colour and the answer.
            byte[] data = [.. U32(seat.Colour), .. U32(seat.Id), .. U32(GameMessage.Simultaneous), .. U32(0x24), .. U32(0), .. U32(3), .. U32(GameMessage.Acknowledged), .. U32(seat.Colour), .. U32(1)];
            logger.LogInformation("Game {Session} {Seat:x8} is away and done; the relay told {From:x8} it is ready for the world", session.Info.Name, seat.Id, sender.Id);
            Deliver(session, seat, 0, data, GameMessage.Parse(data));
        }
    }

    private void Chat(IRelayPeer peer, FrameReader r)
    {
        var from = r.U32(); var to = r.U32(); var flags = r.U32(); var text = r.Str();
        if (!r.Ok || !Member(peer, out var session) || !session.Entities.TryGetValue(from, out var sender) || sender.Owner != peer) return;
        var group = to != 0 && session.Entities.TryGetValue(to, out var target) && target.Group ? to : 0;
        foreach (var recipient in Recipients(session, from, to))
            recipient.Owner.Post(new FrameWriter(RelayProtocol.ChatMessage).U32(from).U32(recipient.Id).U32(group).U32(flags).Str(text).Finish());
        logger.LogInformation("Chat in {Session} from {From:x8}: {Text}", session.Info.Name, from, text);
    }

    private void SetName(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var id = r.U32(); r.U32(); var shortName = r.Str(); var longName = r.Str();
        if (!Member(peer, out var session) || !session.Entities.TryGetValue(id, out var e)) { Reply(peer, request, RelayProtocol.ErrInvalidPlayer); return; }
        e.Short = shortName; e.Long = longName;
        Reply(peer, request, RelayProtocol.Ok);
        Others(session, peer, new FrameWriter(RelayProtocol.Name).U32(id).Str(shortName).Str(longName).Finish());
    }

    private void SetData(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var id = r.U32(); r.U32(); var data = r.Blob();
        if (!Member(peer, out var session) || !session.Entities.TryGetValue(id, out var e)) { Reply(peer, request, RelayProtocol.ErrInvalidPlayer); return; }
        e.Data = data;
        Reply(peer, request, RelayProtocol.Ok);
        Others(session, peer, new FrameWriter(RelayProtocol.Data).U32(id).Blob(data).Finish());
    }

    private void SetSession(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var info = RelaySessionInfo.Read(r);
        if (!r.Ok || !Member(peer, out var session)) { Reply(peer, request, RelayProtocol.ErrInvalidParams); return; }
        session.Info = info with { Instance = session.Info.Instance };
        Reply(peer, request, RelayProtocol.Ok);
        var w = new FrameWriter(RelayProtocol.Session); session.Current.Write(w);
        Others(session, peer, w.Finish());
    }

    private void GroupMember(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var group = r.U32(); var player = r.U32(); var add = r.U32() != 0;
        if (!Member(peer, out var session) || !session.Entities.TryGetValue(group, out var g) || !g.Group) { Reply(peer, request, RelayProtocol.ErrInvalidGroup); return; }
        if (!session.Entities.TryGetValue(player, out var p) || p.Group) { Reply(peer, request, RelayProtocol.ErrInvalidPlayer); return; }
        if (add) { if (!g.Members.Contains(player)) g.Members.Add(player); } else g.Members.Remove(player);
        Reply(peer, request, RelayProtocol.Ok);
        Others(session, peer, new FrameWriter(RelayProtocol.Member).U32(group).U32(player).U32(add ? 1u : 0u).Finish());
    }

    private void GroupInGroup(IRelayPeer peer, FrameReader r)
    {
        var request = r.U32(); var parent = r.U32(); var group = r.U32(); var add = r.U32() != 0;
        if (!Member(peer, out var session) || !session.Entities.TryGetValue(parent, out var p) || !p.Group ||
            !session.Entities.TryGetValue(group, out var g) || !g.Group) { Reply(peer, request, RelayProtocol.ErrInvalidGroup); return; }
        if (add) { if (!p.Subgroups.Contains(group)) p.Subgroups.Add(group); } else p.Subgroups.Remove(group);
        Reply(peer, request, RelayProtocol.Ok);
        Others(session, peer, new FrameWriter(RelayProtocol.GroupInGroupChanged).U32(parent).U32(group).U32(add ? 1u : 0u).Finish());
    }

    private void Leave(IRelayPeer peer)
    {
        claims.Remove(peer);
        if (!membership.Remove(peer, out var session)) return;
        session.Peers.Remove(peer);
        if (session.Started)
        {
            foreach (var player in session.Entities.Values.Where(e => e.Owner == peer && !e.Group).ToList()) Hold(session, peer, player);
            // The host role stays with the host's seat (the server player) until someone reclaims it.
            if (session.Host == peer && (session.Entities.GetValueOrDefault(RelayProtocol.ServerPlayerId) ?? session.Entities.Values.FirstOrDefault(e => e.Owner is AwaySeat)) is { Owner: AwaySeat } away)
                session.Host = away.Owner;
            logger.LogInformation("Relay client {Peer} left started session {Name}; {Live} live clients remain", peer.Label, session.Info.Name, session.Peers.Count);
            return;
        }
        foreach (var player in session.Entities.Values.Where(e => e.Owner == peer && !e.Group).ToList()) Remove(session, player, peer);
        logger.LogInformation("Relay client {Peer} left session {Name}", peer.Label, session.Info.Name);
        if (session.Peers.Count == 0) { sessions.Remove(session); logger.LogInformation("Relay session {Name} closed", session.Info.Name); return; }
        if (session.Host == peer)
        {
            if ((session.Info.Flags & RelayProtocol.SessionMigrateHost) != 0)
            {
                session.Host = session.Peers[0];
                session.Host.Post(new FrameWriter(RelayProtocol.Host).Finish());
                logger.LogInformation("Relay session {Name} host migrated to {Peer}", session.Info.Name, session.Host.Label);
            }
            else
            {
                var lost = new FrameWriter(RelayProtocol.SessionLost).Finish();
                foreach (var other in session.Peers.ToList()) { other.Post(lost); membership.Remove(other); }
                sessions.Remove(session);
            }
        }
    }

    /// <summary>
    /// Keeps a departed player's seat in a started game. Other clients are not told: their
    /// engines still see the player, and messages addressed to it are retained for the seat.
    /// </summary>
    private void Hold(RelaySession session, IRelayPeer peer, RelayEntity player)
    {
        if (player.Owner is AwaySeat) return;
        player.Owner = new AwaySeat($"away:{player.Short}"); player.AwaySince = DateTimeOffset.UtcNow;
        logger.LogInformation("Relay seat {Id:x8} '{Name}' in {Session} is away (was {Peer})", player.Id, player.Short, session.Info.Name, peer.Label);
    }
}

/// <summary>Placeholder owner of a held seat. Its messages stay in the seat's delivery log.</summary>
public sealed class AwaySeat(string label) : IRelayPeer
{
    public string Label { get; } = label;
    public void Post(byte[] frame) { }
}

/// <summary>
/// Engine message header (sender colour, sender id, id, size), followed by the payload at +0x14.
/// HD's simultaneous-turn messages (0x8A2) carry a word count there and their code at +0x18.
/// </summary>
public readonly record struct GameMessage(uint Id, uint Size, uint Sub, uint Code, int Length)
{
    public const uint LoadGame = 0x3E8, LoadChunk = 0x3E9, LoadResend = 0x3EA, LoadEnd = 0x3EB, BattleStart = 0x3ED, Departure = 0x3F6, CurrentPlayer = 0x3F8,
        LoadReceived = 0x438, LoadReceipt = 0x439, Simultaneous = 0x8A2;
    /// <summary>Simultaneous-turn codes: a player is done; it asks the next in the chain whether it is ready for the world; the answer.</summary>
    public const uint Done = 0x1001, Ready = 0x1002, Acknowledged = 0x1003;
    public static GameMessage Parse(byte[] data)
    {
        uint At(int offset) => data.Length >= offset + 4 ? BitConverter.ToUInt32(data, offset) : 0;
        return new(At(8), At(12), At(0x14), At(0x18), data.Length);
    }
    public bool Traced => Id is LoadGame or LoadEnd or LoadResend or BattleStart or Departure or CurrentPlayer or LoadReceipt or Simultaneous;
    public override string ToString() => Id == Simultaneous ? $"0x{Id:x}/{Code:x} ({Length} B)" : $"0x{Id:x} ({Length} B)";
}

/// <summary>Development journal of every game message in a session, for offline protocol analysis.</summary>
public sealed class RelayJournal : IDisposable
{
    private readonly FileStream file;
    private RelayJournal(FileStream file) => this.file = file;
    public void Dispose() => file.Dispose();
    public static RelayJournal Open(string directory, RelaySessionInfo info)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{info.Instance:N}.bin");
        return new(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
    }
    // Record: i64 unix ms, u32 from, u32 to, u32 length, bytes.
    public void Record(uint from, uint to, byte[] data)
    {
        Span<byte> header = stackalloc byte[20];
        BitConverter.TryWriteBytes(header, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        BitConverter.TryWriteBytes(header[8..], from); BitConverter.TryWriteBytes(header[12..], to); BitConverter.TryWriteBytes(header[16..], data.Length);
        file.Write(header); file.Write(data); file.Flush();
    }
}
