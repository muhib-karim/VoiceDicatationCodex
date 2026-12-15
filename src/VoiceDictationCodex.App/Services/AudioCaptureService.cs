using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using VoiceDictationCodex.Core.Audio;
using VoiceDictationCodex.Core.Native;

namespace VoiceDictationCodex.Services;

public interface IAudioCapture : IDisposable
{
    /// <summary>Raised once per recording when the in-memory buffer is full.</summary>
    event EventHandler? BufferLimitReached;

    void Start(int deviceNumber = 0);

    /// <summary>Stops the device and returns the captured PCM. Does not block the calling thread.</summary>
    Task<byte[]> StopAsync();
}

public class AudioCaptureService : IAudioCapture
{
    /// <summary>Thirty minutes of 16 kHz mono 16-bit PCM.</summary>
    public const int DefaultMaxBufferedBytes = 16000 * 2 * 60 * 30;

    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<int, IWaveIn> _deviceFactory;
    private readonly int _maxBufferedBytes;
    private readonly TimeSpan _stopTimeout;
    private readonly object _gate = new();

    private IWaveIn? _waveIn;
    private PcmChunkBuffer? _buffer;
    private TaskCompletionSource<bool>? _stopped;
    private bool _limitReported;
    private int _stopping;

    public AudioCaptureService()
        : this(CreateDevice, DefaultMaxBufferedBytes, DefaultStopTimeout)
    {
    }

    internal AudioCaptureService(Func<int, IWaveIn> deviceFactory, int maxBufferedBytes, TimeSpan stopTimeout)
    {
        _deviceFactory = deviceFactory;
        _maxBufferedBytes = maxBufferedBytes;
        _stopTimeout = stopTimeout;
    }

    public event EventHandler<byte[]>? AudioChunkAvailable;

    public event EventHandler<VdcMeterResult>? AudioLevelMeasured;

    public event EventHandler? BufferLimitReached;

    public bool IsRecording
    {
        get
        {
            lock (_gate)
            {
                return _waveIn is not null;
            }
        }
    }

    public void Start(int deviceNumber = 0)
    {
        IWaveIn waveIn;
        lock (_gate)
        {
            if (_waveIn is not null)
            {
                throw new InvalidOperationException("Audio capture is already running.");
            }

            waveIn = _deviceFactory(deviceNumber);
            _waveIn = waveIn;
            _buffer = new PcmChunkBuffer(_maxBufferedBytes);
            _stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _limitReported = false;
            Volatile.Write(ref _stopping, 0);
        }

        waveIn.DataAvailable += OnDataAvailable;
        waveIn.RecordingStopped += OnRecordingStopped;
        try
        {
            waveIn.StartRecording();
        }
        catch
        {
            // The device could not be opened: release it so that a later Start can succeed.
            Release(waveIn);
            throw;
        }
    }

    public async Task<byte[]> StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0)
        {
            return Array.Empty<byte>();
        }

        IWaveIn? waveIn;
        TaskCompletionSource<bool>? stopped;
        lock (_gate)
        {
            waveIn = _waveIn;
            stopped = _stopped;
        }

        if (waveIn is null || stopped is null)
        {
            Volatile.Write(ref _stopping, 0);
            return Array.Empty<byte>();
        }

        try
        {
            waveIn.StopRecording();

            // The device delivers its last buffers and then raises RecordingStopped. WaveInEvent posts that
            // event to the thread that created it, so this must be awaited rather than blocked on.
            await Task.WhenAny(stopped.Task, Task.Delay(_stopTimeout)).ConfigureAwait(false);
        }
        catch
        {
            Release(waveIn);
            throw;
        }

        return Release(waveIn);
    }

    public void Dispose()
    {
        IWaveIn? waveIn;
        lock (_gate)
        {
            waveIn = _waveIn;
        }

        if (waveIn is not null)
        {
            Release(waveIn);
        }

        GC.SuppressFinalize(this);
    }

    private static IWaveIn CreateDevice(int deviceNumber)
    {
        return new WaveInEvent
        {
            DeviceNumber = deviceNumber,
            WaveFormat = new WaveFormat(16000, 1)
        };
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs args)
    {
        var limitReached = false;
        lock (_gate)
        {
            if (_buffer is null)
            {
                return;
            }

            var written = _buffer.Write(args.Buffer.AsSpan(0, args.BytesRecorded));
            if (written < args.BytesRecorded && !_limitReported)
            {
                _limitReported = true;
                limitReached = true;
            }
        }

        var levelHandler = AudioLevelMeasured;
        if (levelHandler is not null && args.BytesRecorded >= 2)
        {
            var sampleCount = args.BytesRecorded / 2;
            var scratch = ArrayPool<float>.Shared.Rent(sampleCount);
            try
            {
                AudioDspProcessor.Pcm16ToFloat32AndMeter(
                    args.Buffer.AsSpan(0, args.BytesRecorded),
                    scratch.AsSpan(0, sampleCount),
                    out var meter);
                levelHandler(this, meter);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(scratch);
            }
        }

        var chunkHandler = AudioChunkAvailable;
        if (chunkHandler is not null && args.BytesRecorded > 0)
        {
            chunkHandler(this, args.Buffer.AsSpan(0, args.BytesRecorded).ToArray());
        }

        if (limitReached)
        {
            BufferLimitReached?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs args)
    {
        TaskCompletionSource<bool>? stopped;
        lock (_gate)
        {
            stopped = _stopped;
        }

        stopped?.TrySetResult(true);
    }

    /// <summary>Detaches and disposes the device and returns what was captured. Safe to call more than once.</summary>
    private byte[] Release(IWaveIn waveIn)
    {
        byte[] data;
        lock (_gate)
        {
            if (!ReferenceEquals(_waveIn, waveIn))
            {
                return Array.Empty<byte>();
            }

            data = _buffer?.ToArray() ?? Array.Empty<byte>();
            _buffer?.Dispose();
            _buffer = null;
            _waveIn = null;
            _stopped = null;
            Volatile.Write(ref _stopping, 0);
        }

        waveIn.DataAvailable -= OnDataAvailable;
        waveIn.RecordingStopped -= OnRecordingStopped;
        try
        {
            waveIn.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Device already disposed.
        }

        return data;
    }
}
