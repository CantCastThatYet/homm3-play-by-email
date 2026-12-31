using HeroesLobby.Contracts;
using HeroesLobby.Server.Relay;
using Xunit;

namespace HeroesLobby.Tests;

public class MergerTests
{
    private static RelayCapture Capture(string kind, int day = 1) => new("", kind, 0, day, 1, 1, 0, 0, "", "player", default);

    [Fact]
    public void OnlyTheHeadEndingLastNeedsToRestartTheBarrier()
    {
        var st = new byte[156];
        st[0x90] = 1; // Red is not participating
        foreach (var color in new[] { 1, 2, 4 })
        {
            st[0x50 + color * 6 + 3] = 1;
            st[0x50 + color * 6 + 1] = 1;
        }
        Assert.True(NativeResumeImage.NeedsBarrier("completion", 1, st));
        Assert.False(NativeResumeImage.NeedsBarrier("completion", 2, st));
        Assert.False(NativeResumeImage.NeedsBarrier("current", 1, st));
        st[0x50 + 4 * 6 + 1] = 0;
        Assert.False(NativeResumeImage.NeedsBarrier("completion", 1, st));
    }

    [Fact]
    public void ReplayingTheLastDoneCannotRewindOtherGameplayOrUnansweredFrames()
    {
        var red = new RelayEntity { Id = 1, Group = false, Owner = new AwaySeat("Red"), Colour = 0 };
        static byte[] Frame(uint id, uint code = 0)
        {
            byte[] data = [.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(2u), .. BitConverter.GetBytes(id),
                .. BitConverter.GetBytes(32u), .. new byte[4], .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(code), .. BitConverter.GetBytes(1u)];
            return new FrameWriter(RelayProtocol.Deliver).U32(2).U32(1).Blob(data).Finish();
        }
        red.Delivered.Add(Frame(GameMessage.LoadEnd));
        red.Delivered.Add(Frame(GameMessage.Simultaneous, GameMessage.Done));
        red.Delivered.Add(Frame(GameMessage.Simultaneous, 0xD));
        red.Delivered.Add(Frame(GameMessage.BattleStart));
        red.Heard = 2;
        Assert.Equal(1, RelayHub.BarrierReplayStart(red, 2));
        Assert.Equal(3, RelayHub.BarrierReplayStart(red, 3));
        red.Heard = 4;
        Assert.Equal(1, RelayHub.BarrierReplayStart(red, 3));
        Assert.Equal(4, RelayHub.BarrierReplayStart(red, 4));
        Assert.Equal(1, RelayHub.BarrierReplayStart(red, 1));
        Assert.Equal(5, RelayHub.BarrierReplayStart(red, 5));
    }

    [Fact]
    public void CrashAfterTheHandoffDoesNotSendTheSameWorldTwice()
    {
        var red = new RelayEntity { Id = 1, Group = false, Owner = new AwaySeat("Red"), Colour = 0 };
        static byte[] Frame(uint id, uint sender = 2)
        {
            byte[] data = [.. BitConverter.GetBytes(sender - 1), .. BitConverter.GetBytes(sender), .. BitConverter.GetBytes(id),
                .. BitConverter.GetBytes(20u), .. new byte[4]];
            return new FrameWriter(RelayProtocol.Deliver).U32(sender).U32(1).Blob(data).Finish();
        }
        var save = Capture("completion") with { Consumed = 1 };
        red.Delivered.AddRange([Frame(GameMessage.Simultaneous), Frame(GameMessage.Simultaneous),
            Frame(GameMessage.LoadReceived), Frame(GameMessage.LoadReceipt), Frame(GameMessage.CurrentPlayer), Frame(GameMessage.BattleStart)]);
        Assert.Equal(4, RelayHub.RecoveredHeard(red, save));
        Assert.Equal(1, RelayHub.RecoveredHeard(red, save with { Kind = "current" }));
        red.Delivered[3] = Frame(GameMessage.LoadReceipt, 3);
        Assert.Equal(1, RelayHub.RecoveredHeard(red, save));
        red.Delivered[3] = Frame(GameMessage.LoadReceipt);
        red.Delivered[1] = Frame(GameMessage.BattleStart);
        Assert.Equal(1, RelayHub.RecoveredHeard(red, save));
        red.Heard = 5;
        Assert.Equal(5, RelayHub.RecoveredHeard(red, save));
    }

    [Fact]
    public void OpeningTheDayCannotBeStarvedByAnotherGame()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        Assert.True(MergerService.CanStart(a, [a], 1));
        Assert.False(MergerService.CanStart(b, [a], 1));
        Assert.True(MergerService.CanStart(b, [a], 2));
        Assert.True(MergerService.CanStart(a, [a, b], 2));
        Assert.False(MergerService.CanStart(a, [a, b, a], 2));
        Assert.True(MergerService.CanStart(a, [a, b, a], 2, defending: 1));
        Assert.False(MergerService.CanStart(a, [a, b, a, a], 2, defending: 1));
        Assert.True(MergerService.CanStart(b, [a, b, a], 2));
    }

    [Fact]
    public void ThreePlayersOnlyNeedTheAwayMiddleSeatWhenOthersAreLive()
    {
        var game = new RelayGameView(Guid.NewGuid(), "Simultaneous", true, 2, [
            new(1, "Red", "r", false, null, 1, 1, 0, 0, true),
            new(2, "Green", "g", true, null, 1, 1, 0, 2, true),
            new(3, "Blue", "b", false, null, 1, 1, 0, 3, true)
        ]);
        var needed = Assert.Single(MergerService.Pending([game], (_, _) => Capture("completion")));
        Assert.Equal(2u, needed.Seat.Id);
        var sequential = game with { Seats = game.Seats.Select(s => s with { LiveOnly = true }).ToList() };
        Assert.Empty(MergerService.Pending([sequential], (_, _) => Capture("completion")));
        Assert.Empty(MergerService.Pending([game], (_, seat) => Capture(seat == 2 ? "current" : "completion")));
    }

    [Fact]
    public void DefenceNeedsAnAiAttackFromTheLastEngineAndExplicitOptIn()
    {
        var red = new RelayEntity { Id = 1, Group = false, Owner = new AwaySeat("Red"), Colour = 0 };
        var blue = new RelayEntity { Id = 2, Group = false, Owner = new AwaySeat("Blue"), Colour = 1 };
        static byte[] Frame(uint sender, uint id, uint current = 0)
        {
            byte[] data = [.. BitConverter.GetBytes(sender - 1), .. BitConverter.GetBytes(sender), .. BitConverter.GetBytes(id),
                .. BitConverter.GetBytes(24u), .. new byte[4], .. BitConverter.GetBytes(current)];
            return new FrameWriter(RelayProtocol.Deliver).U32(sender).U32(1).Blob(data).Finish();
        }
        bool Waiting() => RelayHub.AiBattleWaiting(red, [red, blue]);
        red.Delivered.Add(Frame(2, GameMessage.BattleStart));
        Assert.False(Waiting());
        red.Delivered.Clear();
        red.Delivered.Add(Frame(2, GameMessage.CurrentPlayer, 1)); // human
        red.Delivered.Add(Frame(2, GameMessage.BattleStart));
        Assert.False(Waiting());
        red.Delivered[0] = Frame(1, GameMessage.CurrentPlayer, 6); // wrong engine
        Assert.False(Waiting());
        red.Delivered[0] = Frame(2, GameMessage.CurrentPlayer, 6);
        Assert.True(Waiting());
        red.Heard = red.Delivered.Count;
        Assert.False(Waiting());

        var game = new RelayGameView(Guid.NewGuid(), "Battle", true, 1, [
            new(1, "Red", "r", true, null, 2, 1, BattleWaiting: true),
            new(2, "Blue", "b", false, null, 1, 2, Colour: 1)
        ]);
        Assert.Empty(MergerService.Pending([game], (_, _) => Capture("completion")));
        Assert.Empty(MergerService.Pending([game], (_, _) => Capture("current"), autoCombat: true));
        Assert.Equal(1u, Assert.Single(MergerService.Pending([game], (_, _) => Capture("completion"), autoCombat: true)).Seat.Id);
    }

    [Fact]
    public void TheMergerTakesAwaySeatsThatAreDoneAndNeeded()
    {
        var id = Guid.NewGuid();
        static RelaySeatView Seat(uint n, bool away, bool mustAct, string? account = "acct") => new(n, $"p{n}", account, away, null, 5, 0, 3, n, mustAct);
        var game = new RelayGameView(id, "G", true, 0,
        [
            Seat(1, true, true),            // away, done, a world to merge: the merger's
            Seat(2, true, false),           // away, nothing waiting that needs it
            Seat(3, false, true),           // online: its own HotA acts
            Seat(4, true, true),            // away mid-turn (latest capture is not an End Turn)
            Seat(5, true, true, null),      // no account to sign the merger in as
        ]);
        var pending = MergerService.Pending([game], (_, seat) => seat == 4 ? Capture("current") : Capture("completion"));
        Assert.Equal([1u], pending.Select(p => p.Seat.Id));
        Assert.Empty(MergerService.Pending([game with { Started = false }], (_, _) => Capture("completion")));
        Assert.Empty(MergerService.Pending([game], (_, _) => null));
    }

    [Fact]
    public void TheFirstPlayerOpensANewDayThatWaitsForIt()
    {
        // Blue (the last) changed the day for Red (the first), who is away: Red's merger takes the day
        // in and announces it. A later player with only the new day waiting is left to its return.
        var id = Guid.NewGuid();
        var red = new RelaySeatView(1, "red", "a", true, null, 9, 0, 3, Colour: 0, MustAct: false, DayWaiting: true);
        var green = new RelaySeatView(2, "green", "b", true, null, 9, 0, 3, Colour: 2, MustAct: false, DayWaiting: true);
        var blue = new RelaySeatView(3, "blue", "c", false, null, 9, 0, 9, Colour: 3);
        var pending = MergerService.Pending([new RelayGameView(id, "G", true, 1, [red, green, blue])], (_, _) => Capture("completion"));
        Assert.Equal([1u], pending.Select(p => p.Seat.Id));
    }

    [Fact]
    public void ASeatBehindTheGamesDayIsLeftToItsPlayer()
    {
        // Red ended day 1 and left; Blue changed the day. Red's day-2 world waits in its log, and
        // its own HotA replays the AI turns on its return: not the merger's business.
        var id = Guid.NewGuid();
        var game = new RelayGameView(id, "G", true, 0, [new(1, "red", "a", true, null, 9, 0, 3, 0, true), new(2, "blue", "b", true, null, 9, 0, 9, 3, false)]);
        Assert.Empty(MergerService.Pending([game], (_, seat) => seat == 1 ? Capture("completion", day: 1) : Capture("current", day: 2)));
        Assert.Single(MergerService.Pending([game], (_, seat) => seat == 1 ? Capture("completion", day: 2) : Capture("current", day: 2)));
    }

    [Fact]
    public void ASeatMustActOnAPredecessorsWorldOrASuccessorsDone()
    {
        static byte[] Frame(uint sender, uint id, uint code)
        {
            // Engine message: colour, id, message, size, an unused word; then the word count and the code.
            byte[] message = [.. BitConverter.GetBytes(sender), .. BitConverter.GetBytes(7u), .. BitConverter.GetBytes(id), .. BitConverter.GetBytes(0x24u), .. new byte[4], .. BitConverter.GetBytes(3u), .. BitConverter.GetBytes(code), .. new byte[8]];
            return new FrameWriter(RelayProtocol.Deliver).U32(1).U32(2).Blob(message).Finish();
        }
        var blue = new RelayEntity { Id = 2, Group = false, Owner = new AwaySeat("x"), Colour = 3 };
        blue.Delivered.Add(Frame(0, GameMessage.Simultaneous, GameMessage.Ready));
        Assert.False(RelayHub.MustAct(blue));
        blue.Delivered.Add(Frame(0, GameMessage.LoadGame, 0));                  // Red's world is still being sent
        Assert.False(RelayHub.MustAct(blue));
        blue.Delivered.Add(Frame(0, GameMessage.LoadEnd, 0));
        Assert.True(RelayHub.MustAct(blue));
        blue.Heard = blue.Delivered.Count;
        Assert.False(RelayHub.MustAct(blue));
        blue.Delivered.Add(Frame(5, GameMessage.LoadGame, 0));
        Assert.Equal((false, false), RelayHub.Waiting(blue));
        blue.Delivered.Add(Frame(5, GameMessage.LoadEnd, 0));                  // the new day from a later colour: the player's
        Assert.Equal((false, true), RelayHub.Waiting(blue));
        blue.Delivered.Add(Frame(5, GameMessage.Simultaneous, GameMessage.Done)); // a later colour is done and will ask for Blue's world
        Assert.True(RelayHub.MustAct(blue));
        Assert.Equal((false, true), RelayHub.Waiting(blue, first: false));
    }
}
