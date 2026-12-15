using System;
using System.Buffers;
using System.Collections.Generic;

namespace VoiceDictationCodex.Core.Audio;

/// <summary>
/// Bounded PCM capture buffer backed by fixed-size <see cref="ArrayPool{T}"/> slabs.
/// Avoids Large Object Heap reallocations caused by growing a <see cref="System.IO.MemoryStream"/>.
/// </summary>
public sealed class PcmChunkBuffer : IDisposable
{
    private const int SlabSize = 32768; // 32 KB (< 85 KB LOH threshold)

    private readonly int _maxBytes;
    private readonly List<(byte[] Slab, int Used)> _slabs = new();
    private int _length;
    private bool _disposed;

    public PcmChunkBuffer(int maxBytes)
    {
        if (maxBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        _maxBytes = maxBytes;
    }

    public int Length => _length;

    public int Write(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var room = _maxBytes - _length;
        var toWrite = Math.Min(room, data.Length);
        if (toWrite <= 0)
        {
            return 0;
        }

        var remaining = data[..toWrite];
        while (!remaining.IsEmpty)
        {
            if (_slabs.Count == 0 || _slabs[^1].Used == _slabs[^1].Slab.Length)
            {
                var rent = ArrayPool<byte>.Shared.Rent(SlabSize);
                _slabs.Add((rent, 0));
            }

            var (slab, used) = _slabs[^1];
            var chunk = Math.Min(slab.Length - used, remaining.Length);
            remaining[..chunk].CopyTo(slab.AsSpan(used, chunk));
            _slabs[^1] = (slab, used + chunk);
            _length += chunk;
            remaining = remaining[chunk..];
        }

        return toWrite;
    }

    public byte[] ToArray()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_length == 0)
        {
            return Array.Empty<byte>();
        }

        var result = new byte[_length];
        var offset = 0;
        foreach (var (slab, used) in _slabs)
        {
            slab.AsSpan(0, used).CopyTo(result.AsSpan(offset, used));
            offset += used;
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var (slab, _) in _slabs)
        {
            ArrayPool<byte>.Shared.Return(slab, clearArray: true);
        }

        _slabs.Clear();
        _length = 0;
    }
}
