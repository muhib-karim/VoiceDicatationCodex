using System;
using System.IO;
using VoiceDictationCodex.Core.Security;

namespace VoiceDictationCodex.Services;

/// <summary>Appends redacted unhandled exceptions to a bounded local log file. Never throws.</summary>
internal static class CrashLog
{
    private const long MaxLogBytes = 1024 * 1024;
    private static readonly object WriteGate = new();

    public static void Write(Exception exception) => Write(exception, AppPaths.LogFolder);

    internal static void Write(Exception exception, string folder)
    {
        try
        {
            var sanitized = LogRedactor.Redact(exception.ToString());
            lock (WriteGate)
            {
                Directory.CreateDirectory(folder);
                var logPath = Path.Combine(folder, "errors.log");
                if (File.Exists(logPath) && new FileInfo(logPath).Length >= MaxLogBytes)
                {
                    File.Move(logPath, logPath + ".1", overwrite: true);
                }

                File.AppendAllText(logPath, $"{DateTime.UtcNow:O} {sanitized}{Environment.NewLine}");
            }
        }
        catch (IOException)
        {
            // Logging is best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Logging is best effort.
        }
    }
}
