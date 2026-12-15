using System;
using System.IO;
using System.Threading.Tasks;
using VoiceDictationCodex.Core.Security;
using VoiceDictationCodex.Core.Storage;
using VoiceDictationCodex.Core.Text;
using Xunit;

namespace VoiceDictationCodex.Core.Tests;

public sealed class TranscriptAndSecurityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "vdc-core-tests-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("[00:00.000 --> 00:02.500] [BLANK_AUDIO] hello world period", "Hello world.")]
    [InlineData("i think comma i'm ready exclamation mark", "I think, I'm ready!")]
    [InlineData("line one new line line two new paragraph paragraph two question mark", "Line one\nLine two\n\nParagraph two?")]
    [InlineData("keep this period discard that scratch that final thought period", "Keep this. Final thought.")]
    [InlineData("keep this period wrong sentence delete last sentence better sentence full stop", "Keep this. Better sentence.")]
    [InlineData("(inaudible) [MUSIC] agenda colon item one semicolon item two", "Agenda: item one; item two")]
    [InlineData("   [BLANK_AUDIO]   ", "")]
    public void Normalize_MatchesExactlyBetweenActiveBackendAndManagedFallback(string raw, string expected)
    {
        var active = TranscriptProcessor.Normalize(raw);
        var managed = TranscriptProcessor.NormalizeManaged(raw);

        Assert.Equal(expected, active);
        Assert.Equal(expected, managed);
    }

    [Fact]
    public void NormalizeBatch_MatchesSingleNormalization()
    {
        var inputs = new[]
        {
            "[BLANK_AUDIO] hello world period",
            "i've tested new line every path exclamation point",
            "first sentence period oops scratch that second sentence question mark",
            "   "
        };

        var batch = TranscriptProcessor.NormalizeBatch(inputs);
        Assert.Equal(inputs.Length, batch.Length);
        for (var i = 0; i < inputs.Length; i++)
        {
            Assert.Equal(TranscriptProcessor.NormalizeManaged(inputs[i]), batch[i]);
        }
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("   \t\r\n  ", 0)]
    [InlineData("hello", 1)]
    [InlineData("hello   world\tfrom\nrust", 4)]
    public void CountWords_ZeroAllocSpanCounterMatchesExpected(string input, int expected)
    {
        Assert.Equal(expected, TranscriptProcessor.CountWords(input.AsSpan()));
    }

    [Fact]
    public void LogRedactor_RedactsCredentialsTokensAndUserPaths()
    {
        var gh = "gh" + "p_" + new string('A', 36);
        var api = "s" + "k" + "-" + new string('x', 32);
        var aws = "AKIA" + "0123456789ABCDEF";
        var raw = $"Failed https://alice:secret99@example.com Authorization: Bearer mySecretToken12345 {gh} {api} {aws} at C:\\Users\\alice\\docs and /home/bob/work";

        var redacted = LogRedactor.Redact(raw);

        Assert.DoesNotContain("secret99", redacted);
        Assert.DoesNotContain("mySecretToken12345", redacted);
        Assert.DoesNotContain(gh, redacted);
        Assert.DoesNotContain(api, redacted);
        Assert.DoesNotContain(aws, redacted);
        Assert.DoesNotContain("\\alice\\", redacted);
        Assert.DoesNotContain("/bob/", redacted);
        Assert.Contains("[REDACTED:CREDENTIALS]", redacted);
        Assert.Contains("[REDACTED:TOKEN]", redacted);
        Assert.Contains("<user>", redacted);
    }

    [Fact]
    public async Task AtomicFileStore_WritesAndReplacesCleanlyWithoutLeavingTempFiles()
    {
        var target = Path.Combine(_tempDir, "nested", "transcript.txt");
        AtomicFileStore.WriteAllTextAtomic(target, "first version");
        Assert.Equal("first version", await File.ReadAllTextAsync(target));

        AtomicFileStore.WriteAllTextAtomic(target, "second version");
        Assert.Equal("second version", await File.ReadAllTextAsync(target));

        var files = Directory.GetFiles(Path.GetDirectoryName(target)!);
        Assert.Single(files);
        Assert.Equal(target, files[0]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
