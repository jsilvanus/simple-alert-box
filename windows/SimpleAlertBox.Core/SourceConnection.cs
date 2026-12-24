using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace SimpleAlertBox.Core;

/// <summary>Why the box cannot reach the source, in words it can show. Never includes the token.</summary>
public enum FailReason
{
    NameNotFound,
    NoAnswer,
    Certificate,
    TokenRefused,
    Other
}

public enum LinkState
{
    Connecting,
    Connected,
    Lost
}

public sealed record LinkStatus(LinkState State, FailReason? Reason, int HttpStatus = 0);

/// <summary>Settings the connection needs. The token is passed separately and is never logged or shown.</summary>
public sealed record SourceSettings(string BaseUrl, string? ConnectAddress);

/// <summary>
/// Connects to the alert source's event stream, reconnects with backoff, replays what was missed (Last-Event-ID)
/// and posts receipts. Runs in the Windows program, so the token never enters the web page.
/// When a connect address is set, the TCP connection goes to that IP, while TLS and the certificate check still use
/// the source's name.
/// </summary>
public sealed class SourceConnection : IDisposable
{
    private readonly Uri baseUri;
    private readonly string? token;
    private readonly HttpClient http;
    private readonly TimeSpan initialBackoff;
    private readonly TimeSpan maxBackoff;
    private CancellationTokenSource? cts;
    private Task? loop;
    private long lastEventId;

    /// <summary>A frame from the source: alert, indicators, or a heartbeat comment.</summary>
    public event Action<SseFrame>? Frame;

    /// <summary>A change of link state (connecting, connected, lost with a reason).</summary>
    public event Action<LinkStatus>? Status;

    public SourceConnection(SourceSettings settings, string? token, TimeSpan? initialBackoff = null, TimeSpan? maxBackoff = null, HttpMessageHandler? handler = null)
    {
        baseUri = new Uri(settings.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        this.token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        this.initialBackoff = initialBackoff ?? TimeSpan.FromSeconds(2);
        this.maxBackoff = maxBackoff ?? TimeSpan.FromSeconds(60);
        http = new HttpClient(handler ?? CreateHandler(settings.ConnectAddress), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>Handler that connects to the given IP when set; TLS and the certificate check keep the source's name.</summary>
    public static SocketsHttpHandler CreateHandler(string? connectAddress)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        if (!string.IsNullOrWhiteSpace(connectAddress))
        {
            var ip = IPAddress.Parse(connectAddress);
            handler.ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return handler;
    }

    public void Start()
    {
        if (loop is not null) return;
        cts = new CancellationTokenSource();
        loop = Run(cts.Token);
    }

    public async Task StopAsync()
    {
        if (cts is null) return;
        cts.Cancel();
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Confirms that an alert was shown. Returns false when the source did not take it; nothing else is sent.</summary>
    public async Task<bool> ReceiptAsync(long id, CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, $"api/v1/screen/alerts/{id}/received"));
            AddAuth(request);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task Run(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Status?.Invoke(new LinkStatus(LinkState.Connecting, null));
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "api/v1/screen/alerts/stream"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                AddAuth(request);
                if (lastEventId > 0) request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId.ToString());
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var code = (int)response.StatusCode;
                    var reason = code is 401 or 403 ? FailReason.TokenRefused : FailReason.Other;
                    throw new SourceRefusedException(reason, code);
                }

                attempt = 0;
                Status?.Invoke(new LinkStatus(LinkState.Connected, null));
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                var parser = new SseParser();
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    foreach (var frame in parser.Feed(line))
                    {
                        if (frame.Id is { } id && id > lastEventId) lastEventId = id;
                        Frame?.Invoke(frame);
                    }
                }
                // The source closed the stream: count it as lost and reconnect.
                throw new SourceRefusedException(FailReason.NoAnswer, 0);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                attempt++;
                Status?.Invoke(new LinkStatus(LinkState.Lost, Classify(ex), ex is SourceRefusedException r ? r.HttpStatus : 0));
                var delay = TimeSpan.FromMilliseconds(Math.Min(maxBackoff.TotalMilliseconds, initialBackoff.TotalMilliseconds * Math.Pow(2, Math.Max(0, attempt - 1))));
                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private void AddAuth(HttpRequestMessage request)
    {
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>Maps a failure to a plain reason. Walks the inner exceptions; never reads or returns the token.</summary>
    public static FailReason Classify(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is SourceRefusedException refused) return refused.Reason;
            if (e is AuthenticationException) return FailReason.Certificate;
            if (e is SocketException socket)
            {
                return socket.SocketErrorCode switch
                {
                    SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData => FailReason.NameNotFound,
                    SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.ConnectionReset => FailReason.NoAnswer,
                    _ => FailReason.Other
                };
            }
        }
        if (ex is TaskCanceledException or TimeoutException) return FailReason.NoAnswer;
        return FailReason.Other;
    }

    public void Dispose()
    {
        cts?.Cancel();
        cts?.Dispose();
        http.Dispose();
    }

    private sealed class SourceRefusedException(FailReason reason, int httpStatus) : Exception($"source refused: {reason}")
    {
        public FailReason Reason { get; } = reason;
        public int HttpStatus { get; } = httpStatus;
    }
}

/// <summary>Plain English for the box, without any address or token.</summary>
public static class FailText
{
    public static string For(FailReason reason) => reason switch
    {
        FailReason.NameNotFound => "the address name was not found",
        FailReason.NoAnswer => "the source does not answer",
        FailReason.Certificate => "the source's certificate is not trusted",
        FailReason.TokenRefused => "the source refused the token",
        _ => "unknown error"
    };
}
