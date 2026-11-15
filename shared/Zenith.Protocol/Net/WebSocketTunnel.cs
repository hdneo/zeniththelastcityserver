using System.Net.WebSockets;

namespace Zenith.Protocol.Net;

/// <summary>Relays a byte stream as binary WebSocket messages.</summary>
public static class WebSocketTunnel
{
    public static async Task RelayAsync(Stream stream, WebSocket socket, CancellationToken stopping)
    {
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var upload = SendAsync(stream, socket, relay.Token);
        var download = ReceiveAsync(stream, socket, relay.Token);
        await Task.WhenAny(upload, download).ConfigureAwait(false);
        await relay.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(upload, download).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException) { }
    }

    private static async Task SendAsync(Stream stream, WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        int length;
        while ((length = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            await socket.SendAsync(buffer.AsMemory(0, length), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
    }

    private static async Task ReceiveAsync(Stream stream, WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var message = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (message.MessageType != WebSocketMessageType.Binary) return;
            await stream.WriteAsync(buffer.AsMemory(0, message.Count), ct).ConfigureAwait(false);
        }
    }
}
