using System.Net;
using System.Net.Sockets;
using SimpleAlertBox.Core;
using Xunit;

namespace SimpleAlertBox.Tests;

public class SourceConnectionTests
{
    private const string Token = "test-screen-token";

    private static string Alert(long id, string title) =>
        $"id: {id}\nevent: alert\ndata: {{\"id\":{id},\"severity\":\"info\",\"source\":\"pitest\",\"key\":\"k{id}\",\"title\":\"{title}\",\"text\":\"\",\"at\":1}}\n\n";

    private static async Task<T> Eventually<T>(Func<T> read, Func<T, bool> done, int timeoutMs = 10000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var value = read();
            if (done(value) || DateTime.UtcNow > until) return value;
            await Task.Delay(25);
        }
    }

    private static SourceConnection Make(string baseUrl, string? connectAddress) =>
        new(new SourceSettings(baseUrl, connectAddress), Token,
            initialBackoff: TimeSpan.FromMilliseconds(50), maxBackoff: TimeSpan.FromMilliseconds(200));

    [Fact]
    public async Task StreamsAlertsReplaysMissedOnesAndConfirmsReceipts()
    {
        await using var source = new FakeSource();
        // First connection: one alert and a heartbeat, then the source closes the stream (a reconnect follows).
        source.Responses.Enqueue((200, Alert(1, "first") + ": keep-alive\n\n"));
        // Second connection: the alert the box missed, after Last-Event-ID.
        source.Responses.Enqueue((200, Alert(2, "second")));

        var frames = new List<SseFrame>();
        var statuses = new List<LinkStatus>();
        using var connection = Make($"http://127.0.0.1:{source.Port}", null);
        connection.Frame += f => { lock (frames) frames.Add(f); };
        connection.Status += s => { lock (statuses) statuses.Add(s); };
        connection.Start();

        var ids = await Eventually(() => { lock (frames) return frames.Where(f => f.Event == "alert").Select(f => f.Id).ToList(); }, list => list.Count >= 2);
        Assert.Equal(new long?[] { 1, 2 }, ids);

        // The token travels only in the Authorization header of the requests.
        var streams = source.Requests.Where(r => r.Path.EndsWith("/stream")).ToList();
        Assert.True(streams.Count >= 2);
        Assert.All(streams, r => Assert.Equal($"Bearer {Token}", r.Auth));
        // The reconnect asks for what was missed.
        Assert.Null(streams[0].LastEventId);
        Assert.Equal("1", streams[1].LastEventId);

        // A receipt goes to the source with the token.
        Assert.True(await connection.ReceiptAsync(2));
        var receiptPath = await Eventually(() => { lock (source.Receipts) return source.Receipts.FirstOrDefault(); }, p => p is not null);
        Assert.Equal("/api/v1/screen/alerts/2/received", receiptPath);
        Assert.Equal($"Bearer {Token}", source.Requests.Last(r => r.Path.EndsWith("/received")).Auth);

        // The box reported that it lost the link in between and came back.
        var sawLost = await Eventually(() => { lock (statuses) return statuses.Any(s => s.State == LinkState.Lost); }, seen => seen);
        Assert.True(sawLost);
        await connection.StopAsync();
    }

    [Fact]
    public async Task ARefusedTokenIsReportedWithoutTheToken()
    {
        await using var source = new FakeSource();
        source.Responses.Enqueue((401, string.Empty));

        var statuses = new List<LinkStatus>();
        using var connection = Make($"http://127.0.0.1:{source.Port}", null);
        connection.Status += s => { lock (statuses) statuses.Add(s); };
        connection.Start();

        var lost = await Eventually(() => { lock (statuses) return statuses.FirstOrDefault(s => s.State == LinkState.Lost); }, s => s is not null);
        Assert.NotNull(lost);
        Assert.Equal(FailReason.TokenRefused, lost!.Reason);
        Assert.Equal(401, lost.HttpStatus);
        Assert.DoesNotContain(Token, FailText.For(lost.Reason!.Value));
        await connection.StopAsync();
    }

    [Fact]
    public async Task ConnectAddressReachesTheSourceWhileTheNameStaysTheSame()
    {
        await using var source = new FakeSource();
        source.Responses.Enqueue((200, Alert(5, "via address")));

        // The name does not resolve anywhere; the connect address sends the connection to the local source.
        var frames = new List<SseFrame>();
        using var connection = Make($"http://alerts.example.invalid:{source.Port}", "127.0.0.1");
        connection.Frame += f => { lock (frames) frames.Add(f); };
        connection.Start();

        var count = await Eventually(() => { lock (frames) return frames.Count(f => f.Event == "alert"); }, n => n >= 1);
        Assert.Equal(1, count);
        var request = source.Requests.First(r => r.Path.EndsWith("/stream"));
        Assert.Equal($"Bearer {Token}", request.Auth);
        await connection.StopAsync();
    }

    [Fact]
    public async Task AnUnknownNameIsReportedAsNameNotFound()
    {
        var statuses = new List<LinkStatus>();
        using var connection = Make("http://no-such-name.invalid:9", null);
        connection.Status += s => { lock (statuses) statuses.Add(s); };
        connection.Start();

        var lost = await Eventually(() => { lock (statuses) return statuses.FirstOrDefault(s => s.State == LinkState.Lost); }, s => s is not null, 20000);
        Assert.NotNull(lost);
        Assert.Equal(FailReason.NameNotFound, lost!.Reason);
        await connection.StopAsync();
    }

    [Fact]
    public async Task NoAnswerIsReportedWhenNothingListens()
    {
        // Take a free port, then close it so that nothing listens there.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var statuses = new List<LinkStatus>();
        using var connection = Make($"http://127.0.0.1:{port}", null);
        connection.Status += s => { lock (statuses) statuses.Add(s); };
        connection.Start();

        var lost = await Eventually(() => { lock (statuses) return statuses.FirstOrDefault(s => s.State == LinkState.Lost); }, s => s is not null);
        Assert.NotNull(lost);
        Assert.Equal(FailReason.NoAnswer, lost!.Reason);
        await connection.StopAsync();
    }
}
