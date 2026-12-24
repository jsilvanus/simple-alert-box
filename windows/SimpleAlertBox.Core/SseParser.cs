namespace SimpleAlertBox.Core;

/// <summary>One complete Server-Sent Events frame. Comment frames are heartbeats.</summary>
public sealed record SseFrame(string Event, string Data, long? Id, bool Comment);

/// <summary>
/// Reads the event stream one line at a time. A blank line ends a frame. Lines starting with ':' are comments
/// (heartbeats) and produce a comment frame. Works with CRLF and LF.
/// </summary>
public sealed class SseParser
{
    private string eventName = "message";
    private readonly List<string> data = new();
    private long? id;
    private bool comment;

    public IEnumerable<SseFrame> Feed(string line)
    {
        if (line.EndsWith('\r')) line = line[..^1];
        if (line.Length == 0)
        {
            if (data.Count > 0 || comment)
            {
                yield return new SseFrame(eventName, string.Join("\n", data), id, comment);
            }
            Reset();
            yield break;
        }
        if (line.StartsWith(':'))
        {
            comment = true;
            yield break;
        }
        var colon = line.IndexOf(':');
        var field = colon < 0 ? line : line[..colon];
        var value = colon < 0 ? string.Empty : line[(colon + 1)..];
        if (value.StartsWith(' ')) value = value[1..];
        switch (field)
        {
            case "event":
                eventName = value.Length == 0 ? "message" : value;
                break;
            case "data":
                data.Add(value);
                break;
            case "id":
                id = long.TryParse(value, out var parsed) ? parsed : id;
                break;
        }
    }

    private void Reset()
    {
        eventName = "message";
        data.Clear();
        id = null;
        comment = false;
    }
}
