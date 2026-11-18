using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Zenith.Protocol.Net;

namespace ZenithLauncher;

internal sealed class ClientProxy(Uri server, HttpMessageInvoker http, string? token = null, bool usePublicApi = false) : IAsyncDisposable
{
    private static readonly byte[] BadRequest = "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n"u8.ToArray();
    private static readonly byte[] BadGateway = "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n"u8.ToArray();
    private static readonly byte[] Connected = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
    private static readonly HashSet<string> CommunityHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "4bb7b.playfabapi.com",
        "844ee.playfabapi.com",
        "d4889.playfabapi.com",
        "ramenvr.sfo3.digitaloceanspaces.com",
    };

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private Task? _accepting;

    public Uri Start()
    {
        _listener.Start();
        _accepting = AcceptAsync(_stopping.Token);
        return new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
    }

    private async Task AcceptAsync(CancellationToken stopping)
    {
        var connections = new HashSet<Task>();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                connections.RemoveWhere(task => task.IsCompletedSuccessfully);
                if (connections.Count >= 64)
                    connections.Remove(await Task.WhenAny(connections).WaitAsync(stopping).ConfigureAwait(false));

                var client = await _listener.AcceptTcpClientAsync(stopping).ConfigureAwait(false);
                connections.Add(TunnelAsync(client, stopping));
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(connections).ConfigureAwait(false);
        }
    }

    private async Task TunnelAsync(TcpClient client, CancellationToken stopping)
    {
        using var downstream = client;
        using var upstream = new TcpClient();
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        opening.CancelAfter(TimeSpan.FromSeconds(10));
        var clientStream = downstream.GetStream();
        try
        {
            var buffer = new byte[8192];
            var (received, headerEnd) = await ReadHeadersAsync(clientStream, buffer, opening.Token).ConfigureAwait(false);
            var target = headerEnd < 0 ? null : ReadConnectTarget(buffer, headerEnd);
            if (target is not { } destination)
            {
                await clientStream.WriteAsync(BadRequest, opening.Token).ConfigureAwait(false);
                return;
            }

            var (host, port) = destination;
            var legacyCommunity = host.EndsWith(".zenithmmo.com", StringComparison.OrdinalIgnoreCase) || CommunityHosts.Contains(host);
            var community = usePublicApi
                ? port == server.Port && host.Equals(server.IdnHost, StringComparison.OrdinalIgnoreCase)
                : port == 443 && legacyCommunity;
            if (usePublicApi && legacyCommunity && !community)
            {
                await clientStream.WriteAsync(BadGateway, opening.Token).ConfigureAwait(false);
                return;
            }
            if (port != 443 && !community)
            {
                await clientStream.WriteAsync(BadRequest, opening.Token).ConfigureAwait(false);
                return;
            }
            var initialPayload = buffer.AsMemory(headerEnd, received - headerEnd);
            if (community && token is not null)
            {
                await RelayAuthenticatedAsync(clientStream, initialPayload, token, opening.Token, stopping).ConfigureAwait(false);
                return;
            }

            try
            {
                await upstream.ConnectAsync(community ? server.IdnHost : host, community ? server.Port : 443, opening.Token).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                await clientStream.WriteAsync(BadGateway, opening.Token).ConfigureAwait(false);
                return;
            }

            var serverStream = upstream.GetStream();
            await clientStream.WriteAsync(Connected, opening.Token).ConfigureAwait(false);
            await serverStream.WriteAsync(initialPayload, opening.Token).ConfigureAwait(false);

            using var tunnel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var upload = clientStream.CopyToAsync(serverStream, tunnel.Token);
            var download = serverStream.CopyToAsync(clientStream, tunnel.Token);
            await Task.WhenAny(upload, download).ConfigureAwait(false);
            await tunnel.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(upload, download).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or WebSocketException or OperationCanceledException)
        {
            // Closing one tunnel must not stop the proxy.
        }
    }

    private async Task RelayAuthenticatedAsync(Stream client, ReadOnlyMemory<byte> initialPayload, string bearer,
        CancellationToken opening, CancellationToken stopping)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {bearer}");
        var tunnel = new UriBuilder(server) { Scheme = "wss", Port = server.Port, Path = "/api/launcher/tunnel" };
        try
        {
            await socket.ConnectAsync(tunnel.Uri, http, opening).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            await client.WriteAsync(BadGateway, opening).ConfigureAwait(false);
            return;
        }

        await client.WriteAsync(Connected, opening).ConfigureAwait(false);
        if (!initialPayload.IsEmpty)
            await socket.SendAsync(initialPayload, WebSocketMessageType.Binary, true, opening).ConfigureAwait(false);
        await WebSocketTunnel.RelayAsync(client, socket, stopping).ConfigureAwait(false);
    }

    private static async Task<(int Received, int HeaderEnd)> ReadHeadersAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var received = 0;
        while (received < buffer.Length)
        {
            var length = await stream.ReadAsync(buffer.AsMemory(received), ct).ConfigureAwait(false);
            if (length == 0) break;

            var searchStart = Math.Max(0, received - 3);
            received += length;
            var end = buffer.AsSpan(searchStart, received - searchStart).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return (received, searchStart + end + 4);
        }
        return (received, -1);
    }

    private static (string Host, int Port)? ReadConnectTarget(byte[] buffer, int headerEnd)
    {
        var lineEnd = buffer.AsSpan(0, headerEnd).IndexOf("\r\n"u8);
        var parts = Encoding.ASCII.GetString(buffer, 0, lineEnd).Split(' ');
        if (parts is not ["CONNECT", var authority, "HTTP/1.0" or "HTTP/1.1"])
            return null;

        var separator = authority.LastIndexOf(':');
        if (separator <= 0 || !ushort.TryParse(authority.AsSpan(separator + 1), out var port) || port == 0)
            return null;
        var host = authority[..separator].TrimEnd('.');
        return Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6
            ? (host.Trim('[', ']'), port) : null;
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        if (_accepting is not null)
            await _accepting.ConfigureAwait(false);
        _stopping.Dispose();
    }
}
