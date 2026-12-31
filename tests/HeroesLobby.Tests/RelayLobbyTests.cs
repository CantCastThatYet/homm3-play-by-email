using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HeroesLobby.Contracts;
using HeroesLobby.Server.Relay;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HeroesLobby.Tests;

public class RelayLobbyTests
{
    private sealed class Peer : IRelayPeer
    {
        public string Label => "host";
        public void Post(byte[] frame) { }
    }

    /// <summary>A lobby connection to the test server's relay port.</summary>
    private sealed class Client : IAsyncDisposable
    {
        private readonly TcpClient tcp = new();
        private NetworkStream stream = null!;

        public static async Task<Client> Connect(LobbyFactory app, string ticket, string name)
        {
            var relay = app.Services.GetRequiredService<RelayServer>();
            await relay.Started;
            var client = new Client();
            await client.tcp.ConnectAsync("127.0.0.1", relay.Port, TestContext.Current.CancellationToken);
            client.stream = client.tcp.GetStream();
            await client.Send(new FrameWriter(RelayProtocol.Hello).U32(RelayProtocol.Version).Str(ticket).Str(name));
            return client;
        }

        public async Task Send(FrameWriter frame) => await stream.WriteAsync(frame.Finish(), TestContext.Current.CancellationToken);

        /// <summary>The next frame of this type, skipping others.</summary>
        public async Task<FrameReader> Next(ushort type)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (true)
            {
                var header = new byte[4];
                await stream.ReadExactlyAsync(header, timeout.Token);
                var frame = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header)];
                await stream.ReadExactlyAsync(frame, timeout.Token);
                if (BinaryPrimitives.ReadUInt16LittleEndian(frame) == type) return new FrameReader(frame, 2);
            }
        }

        public async Task<RelayLobby> State() =>
            JsonSerializer.Deserialize((await Next(RelayProtocol.LobbyState)).Blob(), LobbyJsonContext.Default.RelayLobby)!;
        public async Task<List<RelayChatLine>> Chat() =>
            JsonSerializer.Deserialize((await Next(RelayProtocol.LobbyChatLines)).Blob(), LobbyJsonContext.Default.ListRelayChatLine)!;
        public async Task<(uint Code, string Text)> Notice()
        {
            var r = await Next(RelayProtocol.LobbyNotice);
            return (r.U32(), Encoding.UTF8.GetString(r.Blob()));
        }
        public Task Say(string text) => Send(new FrameWriter(RelayProtocol.LobbyChat).Blob(Encoding.UTF8.GetBytes(text)));

        public async ValueTask DisposeAsync() { tcp.Dispose(); await Task.CompletedTask; }
    }

    private static async Task<string> Token(LobbyFactory app, string name)
    {
        using var http = app.CreateClient();
        var response = await http.PostAsJsonAsync("/api/players", new RegisterPlayer(name), cancellationToken: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PlayerCredentials>(cancellationToken: TestContext.Current.CancellationToken))!.Token;
    }

    private static FrameWriter Session(FrameWriter w, Guid instance, string name, string password) =>
        w.Guid(instance).Guid(Guid.Empty).U32(0).U32(4).U32(0).Str(name).Str(password).U32(0).U32(0).U32(0).U32(0);

    [Fact]
    public async Task WebSocketAcceptsFragmentedHeadersAndMultipleRelayFrames()
    {
        await using var app = new LobbyFactory();
        var ticket = await Token(app, "Ann");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var cancel = deadline.Token;
        using var socket = await app.Server.CreateWebSocketClient().ConnectAsync(new Uri("ws://localhost/api/relay/socket"), cancel);
        byte[] request = [.. new FrameWriter(RelayProtocol.Hello).U32(RelayProtocol.Version).Str(ticket).Str("Ann").Finish(),
            .. new FrameWriter(RelayProtocol.LobbyWatch).Finish()];
        await socket.SendAsync(request.AsMemory(0, 2), WebSocketMessageType.Binary, false, cancel);
        await socket.SendAsync(request.AsMemory(2), WebSocketMessageType.Binary, true, cancel);
        var reply = new byte[4096];
        var result = await socket.ReceiveAsync(reply.AsMemory(), cancel);
        Assert.True(result.EndOfMessage);
        Assert.Equal(result.Count - 4, BinaryPrimitives.ReadInt32LittleEndian(reply));
        Assert.Equal(RelayProtocol.LobbyState, BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(4)));
        var lobby = JsonSerializer.Deserialize(new FrameReader(reply, 6).Blob(), LobbyJsonContext.Default.RelayLobby);
        Assert.Equal("Ann", lobby!.Player);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancel);
    }

    [Fact]
    public async Task AnOfflineDefenderGetsABattleNoticeInTheLobby()
    {
        await using var app = new LobbyFactory();
        var game = Guid.NewGuid();
        var hub = app.Services.GetRequiredService<RelayHub>();
        var ownerToken = await Token(app, "Defender");
        var owner = new Peer();
        var other = new Peer();
        void Handle(Peer peer, FrameWriter frame) => hub.Handle(peer, frame.Finish()[4..]);
        Handle(owner, new FrameWriter(RelayProtocol.Hello).U32(RelayProtocol.Version).Str(ownerToken).Str("Red"));
        Handle(owner, Session(new FrameWriter(RelayProtocol.Open).U32(1).U32(RelayProtocol.OpenCreate), game, "Game", ""));
        Handle(owner, new FrameWriter(RelayProtocol.CreatePlayer).U32(2).U32(RelayProtocol.PlayerServer).Str("Red").Str("").Blob([]));
        Handle(other, Session(new FrameWriter(RelayProtocol.Open).U32(1).U32(RelayProtocol.OpenJoin), game, "Game", ""));
        Handle(other, new FrameWriter(RelayProtocol.CreatePlayer).U32(2).U32(0).Str("Blue").Str("").Blob([]));
        var blue = hub.Games().Single().Seats.Single(s => s.Name == "Blue").Id;
        void Send(uint message) => Handle(other, new FrameWriter(RelayProtocol.Send).U32(blue).U32(1).U32(0)
            .Blob([.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(blue), .. BitConverter.GetBytes(message),
                .. BitConverter.GetBytes(24u), .. new byte[8]]));
        Send(GameMessage.LoadGame);
        hub.Disconnected(owner);
        await using var lobby = await Client.Connect(app, ownerToken, "Red");
        await lobby.Send(new FrameWriter(RelayProtocol.LobbyWatch));
        Assert.Null(Assert.Single((await lobby.State()).Mine).RequiredAction);
        Send(GameMessage.BattleStart);
        var pending = Assert.Single((await lobby.State()).Mine);
        Assert.Equal("Battle", pending.RequiredAction);
        Assert.Equal("Away", pending.State);
        Assert.Equal("Battle", pending.Seats!.Single(s => s.Name == "Red").RequiredAction);
    }

    [Fact]
    public async Task Lobby_is_pushed_over_the_relay_connection()
    {
        await using var app = new LobbyFactory();
        using var http = app.CreateClient();
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync("/api/relay/lobby", TestContext.Current.CancellationToken)).StatusCode);

        // Without a known token the lobby asks the client to sign in again.
        await using (var stranger = await Client.Connect(app, "not-a-token", "Eve"))
        {
            await stranger.Send(new FrameWriter(RelayProtocol.LobbyWatch));
            Assert.Equal(RelayProtocol.NoticeSignIn, (await stranger.Notice()).Code);
        }

        await using var ann = await Client.Connect(app, await Token(app, "Ann"), "Ann");
        await ann.Send(new FrameWriter(RelayProtocol.LobbyWatch));
        var first = await ann.State();
        Assert.Equal("Ann", first.Player);
        Assert.Empty(first.Games); Assert.Empty(first.Mine);
        Assert.Empty(await ann.Chat());

        // A HotA host opens "Duel" through the relay: the session name is "<game>ú<host>". Ann is told without asking.
        var hub = app.Services.GetRequiredService<RelayHub>();
        hub.Handle(new Peer(), Session(new FrameWriter(RelayProtocol.Open).U32(1).U32(RelayProtocol.OpenCreate), Guid.NewGuid(), "DuelúRed", "secret").Finish()[4..]);
        var game = Assert.Single((await ann.State()).Games);
        Assert.Equal(("Duel", "Red", false, 4, true), (game.Name, game.Host, game.Started, game.MaxPlayers, game.Password));

        // Chat reaches every watcher; a new watcher gets the recent lines.
        await ann.Say("  Anyone for a duel?  ");
        Assert.Equal(("Ann", "Anyone for a duel?"), (await ann.Chat()).Select(l => (l.Name, l.Text)).Single());
        await using var bob = await Client.Connect(app, await Token(app, "Bob"), "Bob");
        await bob.Send(new FrameWriter(RelayProtocol.LobbyWatch));
        Assert.Equal("Bob", (await bob.State()).Player);
        Assert.Equal("Anyone for a duel?", Assert.Single(await bob.Chat()).Text);
        await bob.Say("Мне");
        Assert.Equal(("Bob", "Мне"), (await ann.Chat()).Select(l => (l.Name, l.Text)).Single());
        await bob.Say(" ");
        Assert.Equal(RelayProtocol.NoticeText, (await bob.Notice()).Code);

        // A seat Ann creates on the same connection is hers: it shows under her games.
        var mine = Guid.NewGuid();
        await ann.Send(Session(new FrameWriter(RelayProtocol.Open).U32(1).U32(RelayProtocol.OpenCreate), mine, "MineúAnn", ""));
        await ann.Send(new FrameWriter(RelayProtocol.CreatePlayer).U32(2).U32(RelayProtocol.PlayerServer).Str("Ann").Str("Ann").Blob([]));
        RelayLobby state;
        do state = await ann.State(); while (state.Mine.Count == 0);
        Assert.Equal(mine, state.Mine[0].Id);
    }
}
