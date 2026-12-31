using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading.Channels;

namespace HeroesLobby.Server.Relay;

/// <summary>TCP endpoint for game clients' replacement DirectPlay transport and the in-game lobby (Relay:Port, 0 picks a free port, -1 disables).</summary>
public sealed class RelayServer(RelayHub hub, RelayLobbyFeed lobby, IConfiguration config, ILogger<RelayServer> logger) : BackgroundService
{
    public int Port { get; private set; }
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Started => started.Task;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        var port = config.GetValue("Relay:Port", 5090);
        if (port < 0) { started.TrySetResult(); return; }
        var address = IPAddress.Parse(config["Relay:Address"] ?? "0.0.0.0");
        var listener = new TcpListener(address, port);
        try { listener.Start(); }
        catch (SocketException error)
        {
            // The lobby stays usable; game clients will report the relay as unreachable.
            logger.LogError(error, "Game relay could not listen on {Address}:{Port}", address, port);
            started.TrySetResult(); return;
        }
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        logger.LogInformation("Game relay listening on {Address}:{Port}", address, Port);
        started.TrySetResult();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stopping);
                _ = Task.Run(() => Serve(client, stopping), stopping);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task Serve(TcpClient client, CancellationToken stopping)
    {
        using (client)
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            await Serve(new Peer(client.Client.RemoteEndPoint?.ToString() ?? "?"), stream.ReadExactlyAsync,
                (bytes, token) => stream.WriteAsync(bytes, token), stopping);
        }
    }

    // Keep the wire format identical on both transports. A WebSocket fragment may
    // split the length header or payload anywhere, just as a TCP read can.
    public async Task WebSocketRelay(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        async ValueTask Read(Memory<byte> bytes, CancellationToken token)
        {
            while (bytes.Length != 0)
            {
                var result = await socket.ReceiveAsync(bytes, token);
                if (result.MessageType != WebSocketMessageType.Binary) throw new EndOfStreamException();
                bytes = bytes[result.Count..];
            }
        }
        await Serve(new Peer($"ws/{context.Connection.Id}"), Read,
            (bytes, token) => socket.SendAsync(bytes, WebSocketMessageType.Binary, true, token), context.RequestAborted);
    }

    private async Task Serve(Peer peer, Func<Memory<byte>, CancellationToken, ValueTask> read,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send, CancellationToken stopping)
    {
        var writer = Task.Run(async () =>
        {
            try { await foreach (var frame in peer.Outbox.Reader.ReadAllAsync(stopping)) await send(frame, stopping); }
            catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }, stopping);
        try
        {
            var header = new byte[4];
            while (!stopping.IsCancellationRequested)
            {
                await read(header, stopping);
                var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (length < 2 || length > RelayProtocol.MaxFrame) break;
                var frame = new byte[length];
                await read(frame, stopping);
                if (RelayLobbyFeed.Handles(BinaryPrimitives.ReadUInt16LittleEndian(frame))) lobby.Handle(peer, frame);
                else hub.Handle(peer, frame);
            }
        }
        catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception error) { logger.LogError(error, "Relay client {Peer} failed", peer.Label); }
        finally
        {
            lobby.Disconnected(peer);
            hub.Disconnected(peer);
            peer.Outbox.Writer.TryComplete();
            await writer;
            logger.LogInformation("Relay client {Peer} disconnected", peer.Label);
        }
    }

    private sealed class Peer(string label) : IRelayPeer
    {
        public string Label { get; } = label;
        public Channel<byte[]> Outbox { get; } = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        public void Post(byte[] frame) => Outbox.Writer.TryWrite(frame);
    }
}
