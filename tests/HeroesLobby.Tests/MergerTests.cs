using HeroesLobby.Server.Relay;
using Xunit;

namespace HeroesLobby.Tests;

public class MergerTests
{
    private static RelayCapture Capture(string kind, int day = 1) => new("", kind, 0, day, 1, 1, 0, 0, "", "player", default);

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
        blue.Delivered.Add(Frame(0, GameMessage.LoadGame, 0));                  // Red's world to merge
        Assert.True(RelayHub.MustAct(blue));
        blue.Heard = blue.Delivered.Count;
        Assert.False(RelayHub.MustAct(blue));
        blue.Delivered.Add(Frame(5, GameMessage.LoadGame, 0));                  // the new day from a later colour: the player's
        Assert.Equal((false, true), RelayHub.Waiting(blue));
        blue.Delivered.Add(Frame(5, GameMessage.Simultaneous, GameMessage.Done)); // a later colour is done and will ask for Blue's world
        Assert.True(RelayHub.MustAct(blue));
    }
}
