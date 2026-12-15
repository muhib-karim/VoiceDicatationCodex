using System.Text.RegularExpressions;

namespace VoiceDictationCodex.Core.Security;

/// <summary>
/// Redacts embedded URL credentials, authorization tokens, API keys, and home-directory usernames
/// before writing diagnostics or crash logs to disk.
/// </summary>
public static partial class LogRedactor
{
    [GeneratedRegex(@"(?<=://)[^\s/@""'<>:;]+:[^\s/@""'<>;]+(?=@)", RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentialsRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])((?:Bearer|Basic)[ \t]+)([A-Za-z0-9._+/=-]{8,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:github\x5fpat\x5f[A-Za-z0-9_-]{20,}|gh[pousr]_[A-Za-z0-9_-]{20,}|sk\x2d[A-Za-z0-9_-]{16,}|(?:AKIA|ASIA)[A-Z0-9]{16})", RegexOptions.CultureInvariant)]
    private static partial Regex KnownTokenRegex();

    [GeneratedRegex(@"((?:C:\\Users\\|/home/|/Users/))([^\\/\s:""']+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UserPathRegex();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var s = UrlCredentialsRegex().Replace(text, "[REDACTED:CREDENTIALS]");
        s = AuthHeaderRegex().Replace(s, "$1[REDACTED:TOKEN]");
        s = KnownTokenRegex().Replace(s, "[REDACTED:TOKEN]");
        s = UserPathRegex().Replace(s, "$1<user>");
        return s;
    }
}
