namespace SimpleAlertBox.Core;

/// <summary>
/// The picontrol address the "Open picontrol" button opens in the default browser. Only plain http or https
/// addresses are accepted: nothing in the stream or the page can make the program open anything else.
/// </summary>
public static class PicontrolLink
{
    public const int MaxLength = 300;

    /// <summary>The address as stored, or null when it is not an acceptable http or https address.</summary>
    public static string? Normalize(string? text)
    {
        if (!TryParse(text, out var uri)) return null;
        return uri!.AbsoluteUri;
    }

    /// <summary>True only for an absolute http or https address without user name or password.</summary>
    public static bool TryParse(string? text, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length > MaxLength) return false;
        if (trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace)) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo)) return false;
        if (string.IsNullOrEmpty(parsed.Host)) return false;
        uri = parsed;
        return true;
    }
}
