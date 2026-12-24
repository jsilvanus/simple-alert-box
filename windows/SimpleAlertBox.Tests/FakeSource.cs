using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SimpleAlertBox.Tests;

/// <summary>
/// A plain HTTP stand-in for the alert source. Serves the event stream and records receipts. Each stream connection
/// is answered by the next scripted response: a status and a body. A 200 body is sent and then the connection closes.
/// </summary>
internal sealed class FakeSource : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource cts = new();
    private readonly Task loop;

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// <summary>Scripted answers to stream requests, used in order. When empty, the stream answers 200 with no frames.</summary>
    public Queue<(int Status, string Body)> Responses { get; } = new();

    /// <summary>Every request seen: method, path, Authorization header value (or null), Last-Event-ID (or null).</summary>
    public List<(string Method, string Path, string? Auth, string? LastEventId)> Requests { get; } = new();

    /// <summary>Paths of the receipts the source was sent.</summary>
    public List<string> Receipts { get; } = new();

    public FakeSource()
    {
        listener.Start();
        loop = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cts.Token);
            }
            catch
            {
                return;
            }
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var head = await ReadHead(stream);
            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            var method = parts[0];
            var path = parts[1];
            string? auth = null;
            string? lastId = null;
            foreach (var line in lines.Skip(1))
            {
                if (line.StartsWith("Authorization: ", StringComparison.OrdinalIgnoreCase)) auth = line["Authorization: ".Length..];
                if (line.StartsWith("Last-Event-ID: ", StringComparison.OrdinalIgnoreCase)) lastId = line["Last-Event-ID: ".Length..];
            }
            lock (Requests) Requests.Add((method, path, auth, lastId));

            if (method == "POST" && path.EndsWith("/received"))
            {
                lock (Receipts) Receipts.Add(path);
                await Write(stream, "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }

            (int Status, string Body) scripted;
            lock (Responses)
            {
                scripted = Responses.Count > 0 ? Responses.Dequeue() : (200, string.Empty);
            }
            if (scripted.Status != 200)
            {
                await Write(stream, $"HTTP/1.1 {scripted.Status} Refused\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            await Write(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + scripted.Body);
        }
    }

    private static async Task<string> ReadHead(NetworkStream stream)
    {
        var bytes = new List<byte>();
        var buffer = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            bytes.Add(buffer[0]);
            var n = bytes.Count;
            if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n') break;
        }
        return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r', '\n');
    }

    private static async Task Write(NetworkStream stream, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        listener.Stop();
        try { await loop; } catch { }
        cts.Dispose();
    }
}
