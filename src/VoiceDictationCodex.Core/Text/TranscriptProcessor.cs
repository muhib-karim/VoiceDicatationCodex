using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using VoiceDictationCodex.Core.Native;

namespace VoiceDictationCodex.Core.Text;

/// <summary>
/// Voice-command, punctuation, and transcript normalization processor backed by fat-LTO Rust
/// with a 100%-parity pure-C# fallback (<see cref="VdcNativeBridge.DisableEnvVar"/>=1).
/// </summary>
public static partial class TranscriptProcessor
{
    [GeneratedRegex(@"\[([^\]]*)\]|\(([^)]*)\)", RegexOptions.CultureInvariant)]
    private static partial Regex BracketTagRegex();

    /// <summary>Counts whitespace-delimited words without allocating any substrings or arrays.</summary>
    public static int CountWords(ReadOnlySpan<char> text)
    {
        var count = 0;
        var inWord = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return count;
    }

    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        if (VdcNativeBridge.IsRustActive)
        {
            return VdcNativeBridge.NormalizeTranscriptNative(input);
        }

        return NormalizeManaged(input);
    }

    public static string[] NormalizeBatch(IReadOnlyList<string> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0)
        {
            return Array.Empty<string>();
        }

        if (VdcNativeBridge.IsRustActive)
        {
            var sb = new StringBuilder(inputs.Count * 48);
            for (var i = 0; i < inputs.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append('\0');
                }

                sb.Append((inputs[i] ?? string.Empty).Replace('\0', ' '));
            }

            var raw = VdcNativeBridge.NormalizeTranscriptBatchNative(sb.ToString());
            return raw.Split('\0');
        }

        var result = new string[inputs.Count];
        for (var i = 0; i < inputs.Count; i++)
        {
            result[i] = NormalizeManaged(inputs[i] ?? string.Empty);
        }

        return result;
    }

    internal static string NormalizeManaged(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var cleaned = StripWhisperTags(input);
        var rawWords = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (rawWords.Length == 0)
        {
            return string.Empty;
        }

        var tokens = new List<ParsedToken>(rawWords.Length);
        var i = 0;
        while (i < rawWords.Length)
        {
            if (TryMatchVoiceCommand(rawWords, i, out var consumed, out var tok))
            {
                tokens.Add(tok);
                i += consumed;
            }
            else
            {
                tokens.Add(new ParsedToken(TokenKind.Word, rawWords[i]));
                i++;
            }
        }

        var sb = new StringBuilder(cleaned.Length + 8);
        var capNext = true;

        foreach (var tok in tokens)
        {
            switch (tok.Kind)
            {
                case TokenKind.ScratchLast:
                    RemoveLastSentence(sb);
                    capNext = sb.Length == 0 || sb[^1] is '\n' or '.' or '!' or '?';
                    break;

                case TokenKind.NewLine:
                    TrimTrailingSpaces(sb);
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    capNext = true;
                    break;

                case TokenKind.NewParagraph:
                    TrimTrailingSpaces(sb);
                    if (sb.Length > 0)
                    {
                        if (sb[^1] == '\n')
                        {
                            if (sb.Length < 2 || sb[^2] != '\n')
                            {
                                sb.Append('\n');
                            }
                        }
                        else
                        {
                            sb.Append("\n\n");
                        }
                    }

                    capNext = true;
                    break;

                case TokenKind.Punct:
                    TrimTrailingSpaces(sb);
                    sb.Append(tok.Value);
                    if (tok.Value is "." or "!" or "?")
                    {
                        capNext = true;
                    }

                    break;

                case TokenKind.Word:
                    var w = tok.Value;
                    if (sb.Length > 0 && sb[^1] != '\n' && sb[^1] != ' ')
                    {
                        if (w.Length == 1 && w[0] is '.' or ',' or '!' or '?' or ':' or ';')
                        {
                            sb.Append(w);
                            if (w[0] is '.' or '!' or '?')
                            {
                                capNext = true;
                            }

                            continue;
                        }

                        sb.Append(' ');
                    }

                    var wordOut = w switch
                    {
                        "i" => "I",
                        "i'm" => "I'm",
                        "i've" => "I've",
                        "i'll" => "I'll",
                        "i'd" => "I'd",
                        _ when capNext => CapitalizeFirstAscii(w),
                        _ => w
                    };
                    sb.Append(wordOut);
                    capNext = wordOut.Length > 0 && wordOut[^1] is '.' or '!' or '?';
                    break;
            }
        }

        return sb.ToString().Trim();
    }

    private static string StripWhisperTags(string input)
    {
        return BracketTagRegex().Replace(input, match =>
        {
            var body = (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Trim();
            var upper = body.ToUpperInvariant();
            if (upper is "BLANK_AUDIO" or "MUSIC" or "APPLAUSE" or "LAUGHTER" or "SILENCE" or "INAUDIBLE" or "NOISE"
                || upper.Contains("-->", StringComparison.Ordinal))
            {
                return " ";
            }

            return match.Value;
        });
    }

    private static bool TryMatchVoiceCommand(string[] words, int idx, out int consumed, out ParsedToken token)
    {
        var w0 = words[idx].ToLowerInvariant();
        if (idx + 2 < words.Length)
        {
            var w1 = words[idx + 1].ToLowerInvariant();
            var w2 = words[idx + 2].ToLowerInvariant();
            if (w0 == "delete" && w1 == "last" && w2 == "sentence")
            {
                consumed = 3;
                token = new ParsedToken(TokenKind.ScratchLast, string.Empty);
                return true;
            }
        }

        if (idx + 1 < words.Length)
        {
            var w1 = words[idx + 1].ToLowerInvariant();
            switch ((w0, w1))
            {
                case ("new", "paragraph"):
                    consumed = 2;
                    token = new ParsedToken(TokenKind.NewParagraph, string.Empty);
                    return true;
                case ("new", "line"):
                    consumed = 2;
                    token = new ParsedToken(TokenKind.NewLine, string.Empty);
                    return true;
                case ("full", "stop"):
                    consumed = 2;
                    token = new ParsedToken(TokenKind.Punct, ".");
                    return true;
                case ("question", "mark"):
                    consumed = 2;
                    token = new ParsedToken(TokenKind.Punct, "?");
                    return true;
                case ("exclamation", "mark"):
                case ("exclamation", "point"):
                    consumed = 2;
                    token = new ParsedToken(TokenKind.Punct, "!");
                    return true;
                case ("scratch", "that"):
                    consumed = 2;
                    token = new ParsedToken(TokenKind.ScratchLast, string.Empty);
                    return true;
            }
        }

        switch (w0)
        {
            case "period":
                consumed = 1;
                token = new ParsedToken(TokenKind.Punct, ".");
                return true;
            case "comma":
                consumed = 1;
                token = new ParsedToken(TokenKind.Punct, ",");
                return true;
            case "colon":
                consumed = 1;
                token = new ParsedToken(TokenKind.Punct, ":");
                return true;
            case "semicolon":
                consumed = 1;
                token = new ParsedToken(TokenKind.Punct, ";");
                return true;
            default:
                consumed = 0;
                token = default;
                return false;
        }
    }

    private static string CapitalizeFirstAscii(string s)
    {
        if (s.Length == 0)
        {
            return s;
        }

        var c = s[0];
        if (c is >= 'a' and <= 'z')
        {
            return string.Create(s.Length, s, static (span, src) =>
            {
                src.AsSpan().CopyTo(span);
                span[0] = (char)(span[0] - ('a' - 'A'));
            });
        }

        return s;
    }

    private static void TrimTrailingSpaces(StringBuilder sb)
    {
        while (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }
    }

    private static void RemoveLastSentence(StringBuilder sb)
    {
        while (sb.Length > 0 && sb[^1] is ' ' or '\t')
        {
            sb.Length--;
        }

        if (sb.Length == 0)
        {
            return;
        }

        var searchEnd = sb.Length;
        if (sb[searchEnd - 1] is '.' or '!' or '?')
        {
            searchEnd--;
        }

        var cut = 0;
        for (var pos = searchEnd - 1; pos >= 0; pos--)
        {
            if (sb[pos] is '.' or '!' or '?' or '\n')
            {
                cut = pos + 1;
                break;
            }
        }

        sb.Length = cut;
        TrimTrailingSpaces(sb);
    }

    private enum TokenKind
    {
        Word,
        Punct,
        NewLine,
        NewParagraph,
        ScratchLast
    }

    private readonly record struct ParsedToken(TokenKind Kind, string Value);
}
