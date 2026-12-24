using SimpleAlertBox.Core;
using Xunit;

namespace SimpleAlertBox.Tests;

public class PicontrolLinkTests
{
    [Theory]
    [InlineData("https://kehitys.example.invalid/picontrol")]
    [InlineData("http://192.0.2.10:8080/")]
    [InlineData("  https://example.invalid/picontrol  ")]
    public void Accepts_plain_http_and_https_addresses(string text)
    {
        Assert.True(PicontrolLink.TryParse(text, out var uri));
        Assert.NotNull(uri);
        Assert.Contains(uri!.Scheme, new[] { "http", "https" });
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ftp://example.invalid/picontrol")]
    [InlineData("cmd:/c calc")]
    [InlineData("ms-settings:")]
    [InlineData("/picontrol")]
    [InlineData("picontrol.example.invalid")]
    [InlineData("https://user:secret@example.invalid/picontrol")]
    [InlineData("https://")]
    [InlineData("https://example.invalid/a\nb")]
    [InlineData("https://example.invalid/a b")]
    [InlineData("")]
    [InlineData("   ")]
    public void Refuses_anything_else(string text)
    {
        Assert.False(PicontrolLink.TryParse(text, out var uri));
        Assert.Null(uri);
        Assert.Null(PicontrolLink.Normalize(text));
    }

    [Fact]
    public void Refuses_a_very_long_address()
    {
        var text = "https://example.invalid/" + new string('a', PicontrolLink.MaxLength);
        Assert.False(PicontrolLink.TryParse(text, out _));
    }

    [Fact]
    public void Normalize_keeps_the_address_as_an_absolute_uri()
    {
        Assert.Equal("https://example.invalid/picontrol", PicontrolLink.Normalize("https://EXAMPLE.invalid/picontrol"));
    }
}
