using SimpleAlertBox.Core;
using Xunit;

namespace SimpleAlertBox.Tests;

public class SseParserTests
{
    private static List<SseFrame> Parse(params string[] lines)
    {
        var parser = new SseParser();
        return lines.SelectMany(parser.Feed).ToList();
    }

    [Fact]
    public void ReadsAnAlertWithIdAndEvent()
    {
        var frames = Parse("id: 7", "event: alert", "data: {\"id\":7}", "");
        var frame = Assert.Single(frames);
        Assert.Equal("alert", frame.Event);
        Assert.Equal(7, frame.Id);
        Assert.Equal("{\"id\":7}", frame.Data);
        Assert.False(frame.Comment);
    }

    [Fact]
    public void HeartbeatIsACommentFrame()
    {
        var frame = Assert.Single(Parse(": keep-alive", ""));
        Assert.True(frame.Comment);
    }

    [Fact]
    public void JoinsMultiLineDataAndAcceptsCrlf()
    {
        var frame = Assert.Single(Parse("event: alert\r", "data: a\r", "data: b\r", "\r"));
        Assert.Equal("a\nb", frame.Data);
    }

    [Fact]
    public void BlankLinesWithoutFieldsProduceNothing()
    {
        Assert.Empty(Parse("", "", ""));
    }
}
