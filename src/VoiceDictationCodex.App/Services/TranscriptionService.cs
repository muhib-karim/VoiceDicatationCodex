using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VoiceDictationCodex.Core.Text;

namespace VoiceDictationCodex.Services;

public class TranscriptionService : IDisposable
{
    private readonly IWhisperRuntime _runtime;
    private readonly StringBuilder _buffer = new();
    private bool _disposed;

    public bool NormalizeOutput { get; set; }

    public event EventHandler<string>? TextUpdated;

    public TranscriptionService(IWhisperRuntime runtime)
    {
        _runtime = runtime;
        _runtime.TranscriptionReceived += HandleTranscriptionLine;
    }

    /// <summary>Starts the runtime. The task completes when the whisper process has exited.</summary>
    public Task<WhisperExit> StartAsync(string modelPath, CancellationToken cancellationToken = default)
    {
        lock (_buffer)
        {
            _buffer.Clear();
        }

        return _runtime.StartAsync(modelPath, cancellationToken);
    }

    public void Stop()
    {
        _runtime.Stop();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _runtime.TranscriptionReceived -= HandleTranscriptionLine;
        GC.SuppressFinalize(this);
    }

    private void HandleTranscriptionLine(object? sender, string line) => ProcessLine(line);

    internal void ProcessLine(string line)
    {
        string? chunk = null;
        var isJsonObject = false;

        // Avoid throwing JsonException on plain-text lines by checking for a leading '{' first.
        var trimmed = line.AsSpan().TrimStart();
        if (!trimmed.IsEmpty && trimmed[0] == '{')
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    isJsonObject = true;
                    if (doc.RootElement.TryGetProperty("text", out var textElement)
                        && textElement.ValueKind == JsonValueKind.String)
                    {
                        chunk = textElement.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                // Non-JSON output from runtime, treated as raw text below.
            }
        }

        string snapshot;
        lock (_buffer)
        {
            if (isJsonObject)
            {
                if (string.IsNullOrWhiteSpace(chunk))
                {
                    return;
                }

                var toAppend = NormalizeOutput ? TranscriptProcessor.Normalize(chunk) : chunk;
                if (string.IsNullOrWhiteSpace(toAppend))
                {
                    return;
                }

                _buffer.Append(toAppend);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                if (NormalizeOutput)
                {
                    var normalized = TranscriptProcessor.Normalize(line);
                    if (string.IsNullOrWhiteSpace(normalized))
                    {
                        return;
                    }

                    _buffer.AppendLine(normalized);
                }
                else
                {
                    _buffer.AppendLine(line);
                }
            }

            snapshot = _buffer.ToString();
        }

        TextUpdated?.Invoke(this, snapshot);
    }
}
