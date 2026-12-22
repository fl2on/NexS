using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NexS;

internal sealed class WebBridge : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly int socksPort;
    private readonly SemaphoreSlim slots = new(256);
    internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    internal WebBridge(int port)
    {
        socksPort = port;
        listener.Start();
        _ = Task.Run(() => AcceptAsync(stop.Token));
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                if (slots.Wait(0)) _ = ServeAsync(client, token);
                else client.Dispose();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken token)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        session.CancelAfter(TimeSpan.FromSeconds(25));
        using var upstream = new TcpClient();
        using var app = client;
        client.NoDelay = upstream.NoDelay = true;
        bool started = false;
        try
        {
            var local = client.GetStream();
            var buffer = new byte[32768];
            int length = 0;
            int end = -1;
            while (length < buffer.Length && end < 0)
            {
                int count = await local.ReadAsync(buffer.AsMemory(length), session.Token);
                if (count == 0) return;
                length += count;
                end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            }
            if (end < 0) throw new InvalidDataException();
            var lines = Encoding.Latin1.GetString(buffer, 0, end).Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.")) throw new InvalidDataException();
            bool connect = parts[0] == "CONNECT";
            var target = new Uri(connect ? "https://" + parts[1] : parts[1], UriKind.Absolute);
            if ((!connect && target.Scheme != "http") || target.UserInfo.Length != 0 || target.IsLoopback ||
                target.Port < 1 || target.Host.Length == 0) throw new InvalidDataException();
            await upstream.ConnectAsync(IPAddress.Loopback, socksPort, session.Token);
            var remote = upstream.GetStream();
            await OpenSocksAsync(remote, target, session.Token);
            session.CancelAfter(Timeout.Infinite);
            started = true;
            if (connect)
            {
                await local.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), session.Token);
            }
            else
            {
                var request = new StringBuilder($"{parts[0]} {target.PathAndQuery} {parts[2]}\r\nHost: {target.Authority}\r\nConnection: close\r\n");
                foreach (var line in lines.Skip(1))
                {
                    var name = line.Split(':', 2)[0].Trim().ToLowerInvariant();
                    if (name is "host" or "connection" or "proxy-authorization" or "proxy-connection") continue;
                    request.Append(line).Append("\r\n");
                }
                await remote.WriteAsync(Encoding.Latin1.GetBytes(request.Append("\r\n").ToString()), session.Token);
            }
            if (length > end + 4)
                await remote.WriteAsync(buffer.AsMemory(end + 4, length - end - 4), session.Token);
            var send = local.CopyToAsync(remote, session.Token);
            var receive = remote.CopyToAsync(local, session.Token);
            var first = await Task.WhenAny(send, receive);
            if (first == send && send.IsCompletedSuccessfully)
            {
                upstream.Client.Shutdown(SocketShutdown.Send);
                await receive;
            }
            else
            {
                session.Cancel();
                await Task.WhenAll(send, receive);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or FormatException or InvalidDataException or ArgumentException or ObjectDisposedException)
        {
            if (!started && !token.IsCancellationRequested)
            {
                try { await client.GetStream().WriteAsync("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), token); }
                catch (Exception writeError) when (writeError is IOException or InvalidOperationException or OperationCanceledException) { }
            }
        }
        finally { slots.Release(); }
    }

    private static async Task OpenSocksAsync(Stream stream, Uri target, CancellationToken token)
    {
        byte[] host = Encoding.ASCII.GetBytes(target.IdnHost);
        if (host.Length > 255) throw new InvalidDataException();
        // Greeting and CONNECT go in one write: saves a round trip to the phone per connection.
        byte[] request = [5, 1, 0, 5, 1, 0, 3, (byte)host.Length, ..host, (byte)(target.Port >> 8), (byte)target.Port];
        await stream.WriteAsync(request, token);
        byte[] reply = new byte[4];
        await stream.ReadExactlyAsync(reply.AsMemory(0, 2), token);
        if (reply[0] != 5 || reply[1] != 0) throw new IOException();
        await stream.ReadExactlyAsync(reply, token);
        if (reply[0] != 5 || reply[1] != 0) throw new IOException();
        int size = reply[3] switch { 1 => 4, 4 => 16, _ => throw new IOException() };
        await stream.ReadExactlyAsync(new byte[size + 2], token);
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
    }
}
