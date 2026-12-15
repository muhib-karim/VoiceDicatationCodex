using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VoiceDictationCodex.Core.Storage;
using VoiceDictationCodex.Models;

namespace VoiceDictationCodex.Services;

public class JsonModelRepository : IModelRepository, IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly string _metadataPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public JsonModelRepository()
        : this(AppPaths.MetadataFolder)
    {
    }

    public JsonModelRepository(string appDirectory)
    {
        Directory.CreateDirectory(appDirectory);
        _metadataPath = Path.Combine(appDirectory, "models.json");
    }

    public async Task<IReadOnlyList<WhisperModelInfo>> LoadAvailableModelsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WhisperModelInfo?> GetInstalledModelAsync(string id, CancellationToken cancellationToken = default)
    {
        var models = await LoadAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
        return models.FirstOrDefault(model => model.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task SaveModelMetadataAsync(WhisperModelInfo model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);

        // One writer at a time: the save is a read-modify-write of the whole file.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var models = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            var existingIndex = models.FindIndex(m => m.Id.Equals(model.Id, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                models[existingIndex] = model;
            }
            else
            {
                models.Add(model);
            }

            await AtomicFileStore.WriteStreamAtomicAsync(
                _metadataPath,
                (stream, ct) => JsonSerializer.SerializeAsync(stream, models, SerializerOptions, ct),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<List<WhisperModelInfo>> LoadCoreAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_metadataPath))
        {
            return new List<WhisperModelInfo>();
        }

        List<WhisperModelInfo?>? models;
        try
        {
            var stream = File.OpenRead(_metadataPath);
            try
            {
                models = await JsonSerializer.DeserializeAsync<List<WhisperModelInfo?>>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (JsonException)
        {
            // A truncated or hand-edited file must not take the model list down with it.
            QuarantineCorruptFile();
            return new List<WhisperModelInfo>();
        }

        var result = new List<WhisperModelInfo>();
        if (models is null)
        {
            return result;
        }

        foreach (var entry in models)
        {
            if (entry is not null && !string.IsNullOrWhiteSpace(entry.Id))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private void QuarantineCorruptFile()
    {
        try
        {
            File.Move(_metadataPath, _metadataPath + ".corrupt", overwrite: true);
        }
        catch (IOException)
        {
            // Best effort: the next save replaces the file anyway.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort, as above.
        }
    }
}
