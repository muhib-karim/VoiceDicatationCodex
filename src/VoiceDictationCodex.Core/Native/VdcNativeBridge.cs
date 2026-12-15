using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace VoiceDictationCodex.Core.Native;

[StructLayout(LayoutKind.Sequential)]
public readonly struct VdcMeterResult
{
    public float Rms { get; init; }
    public float Peak { get; init; }
    public float RmsDbfs { get; init; }
    public float Zcr { get; init; }
    public uint ClippedSamples { get; init; }
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct VdcVadConfig
{
    public float EnergyThreshold { get; init; }
    public float ZcrMin { get; init; }
    public float ZcrMax { get; init; }
    public uint FrameSamples { get; init; }
    public uint HangoverFrames { get; init; }

    public static VdcVadConfig Default => new()
    {
        EnergyThreshold = 0.015f,
        ZcrMin = 0.005f,
        ZcrMax = 0.45f,
        FrameSamples = 320,
        HangoverFrames = 5
    };
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct VdcVadSummary
{
    public uint TotalFrames { get; init; }
    public uint SpeechFrames { get; init; }
    public float SpeechRatio { get; init; }
    public float MaxFrameRms { get; init; }
}

[StructLayout(LayoutKind.Sequential)]
internal struct VdcBuf
{
    public IntPtr Ptr;
    public UIntPtr Len;
}

public static class VdcNativeBridge
{
    public const string DisableEnvVar = "VDC_DISABLE_RUST";
    public const string LibraryPathEnvVar = "VDC_RUST_LIB";
    private const string LibraryName = "vdc_core";

    private static readonly object InitLock = new();
    private static bool _initialized;
    private static bool _loaded;
    private static string? _resolvedPath;
    private static uint _abiVersion;

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint vdc_abi_version();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void vdc_free_buf(VdcBuf buf);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long vdc_pcm16_to_f32_meter(
        ref byte pcm16Bytes,
        UIntPtr byteLen,
        float gain,
        ref float outF32,
        UIntPtr outCapacity,
        out VdcMeterResult outMeter);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long vdc_f32_to_pcm16(
        ref float samples,
        UIntPtr sampleLen,
        float gain,
        ref byte outPcm16Bytes,
        UIntPtr outByteCapacity);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long vdc_resample_f32(
        ref float input,
        UIntPtr inputLen,
        uint srcRate,
        uint dstRate,
        ref float output,
        UIntPtr outCapacity);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long vdc_vad_analyze_f32(
        ref float samples,
        UIntPtr sampleLen,
        VdcVadConfig config,
        ref byte outFrameFlags,
        UIntPtr outFlagsCapacity,
        out VdcVadSummary outSummary);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern long vdc_vad_analyze_f32(
        ref float samples,
        UIntPtr sampleLen,
        VdcVadConfig config,
        IntPtr outFrameFlags,
        UIntPtr outFlagsCapacity,
        out VdcVadSummary outSummary);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern VdcBuf vdc_normalize_transcript(byte[] textPtr, UIntPtr textLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern VdcBuf vdc_normalize_transcript_batch(byte[] batchPtr, UIntPtr batchLen);

    public static bool IsRustDisabled
        => string.Equals(Environment.GetEnvironmentVariable(DisableEnvVar), "1", StringComparison.Ordinal);

    public static bool IsLibraryLoaded
    {
        get
        {
            EnsureInitialized();
            return _loaded;
        }
    }

    public static bool IsRustActive => !IsRustDisabled && IsLibraryLoaded;

    public static string? ResolvedLibraryPath
    {
        get
        {
            EnsureInitialized();
            return _resolvedPath;
        }
    }

    public static uint AbiVersion
    {
        get
        {
            EnsureInitialized();
            return _abiVersion;
        }
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        lock (InitLock)
        {
            if (_initialized)
            {
                return;
            }

            NativeLibrary.SetDllImportResolver(typeof(VdcNativeBridge).Assembly, ResolveDllImport);
            var libFileName = GetPlatformLibraryFileName();

            foreach (var candidate in EnumerateCandidatePaths(libFileName))
            {
                if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                {
                    continue;
                }

                try
                {
                    if (NativeLibrary.TryLoad(candidate, out var handle))
                    {
                        NativeLibrary.Free(handle);
                        _resolvedPath = candidate;
                        var abi = vdc_abi_version();
                        if (abi == 1)
                        {
                            _abiVersion = abi;
                            _loaded = true;
                            break;
                        }
                    }
                }
                catch
                {
                    // Probe next candidate.
                }
            }

            _initialized = true;
        }
    }

    private static IntPtr ResolveDllImport(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (string.Equals(libraryName, LibraryName, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(_resolvedPath)
            && NativeLibrary.TryLoad(_resolvedPath, out var handle))
        {
            return handle;
        }

        return IntPtr.Zero;
    }

    private static string GetPlatformLibraryFileName()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return "vdc_core.dll";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return "libvdc_core.dylib";
        }

        return "libvdc_core.so";
    }

    private static string[] EnumerateCandidatePaths(string libFileName)
    {
        var list = new System.Collections.Generic.List<string>();
        var overridePath = Environment.GetEnvironmentVariable(LibraryPathEnvVar);
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            list.Add(overridePath.Trim());
        }

        var baseDir = AppContext.BaseDirectory;
        list.Add(Path.Combine(baseDir, libFileName));
        list.Add(Path.Combine(baseDir, "native", libFileName));

        foreach (var start in new[] { baseDir, Environment.CurrentDirectory })
        {
            string? dir = start;
            for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                list.Add(Path.Combine(dir, "rust", "vdc-core", "target", "release", libFileName));
                dir = Path.GetDirectoryName(dir);
            }
        }

        return list.ToArray();
    }

    internal static int Pcm16ToFloat32AndMeterNative(
        ReadOnlySpan<byte> pcm16Bytes,
        float gain,
        Span<float> destination,
        out VdcMeterResult meter)
    {
        if (pcm16Bytes.Length < 2)
        {
            meter = new VdcMeterResult { RmsDbfs = -120.0f };
            return 0;
        }

        var written = vdc_pcm16_to_f32_meter(
            ref MemoryMarshal.GetReference(pcm16Bytes),
            (UIntPtr)pcm16Bytes.Length,
            gain,
            ref MemoryMarshal.GetReference(destination),
            (UIntPtr)destination.Length,
            out meter);
        if (written < 0)
        {
            throw new InvalidOperationException("Native vdc_pcm16_to_f32_meter failed.");
        }

        return checked((int)written);
    }

    internal static int Float32ToPcm16Native(
        ReadOnlySpan<float> samples,
        float gain,
        Span<byte> destinationBytes)
    {
        if (samples.IsEmpty)
        {
            return 0;
        }

        var written = vdc_f32_to_pcm16(
            ref MemoryMarshal.GetReference(samples),
            (UIntPtr)samples.Length,
            gain,
            ref MemoryMarshal.GetReference(destinationBytes),
            (UIntPtr)destinationBytes.Length);
        if (written < 0)
        {
            throw new InvalidOperationException("Native vdc_f32_to_pcm16 failed.");
        }

        return checked((int)written);
    }

    internal static int ResampleFloat32Native(
        ReadOnlySpan<float> input,
        int srcRate,
        int dstRate,
        Span<float> output)
    {
        if (input.IsEmpty)
        {
            return 0;
        }

        var written = vdc_resample_f32(
            ref MemoryMarshal.GetReference(input),
            (UIntPtr)input.Length,
            checked((uint)srcRate),
            checked((uint)dstRate),
            ref MemoryMarshal.GetReference(output),
            (UIntPtr)output.Length);
        if (written < 0)
        {
            throw new InvalidOperationException("Native vdc_resample_f32 failed.");
        }

        return checked((int)written);
    }

    internal static VdcVadSummary AnalyzeVadNative(
        ReadOnlySpan<float> samples,
        VdcVadConfig config,
        Span<byte> frameFlags)
    {
        if (samples.IsEmpty)
        {
            return default;
        }

        long frames;
        VdcVadSummary summary;
        if (frameFlags.IsEmpty)
        {
            frames = vdc_vad_analyze_f32(
                ref MemoryMarshal.GetReference(samples),
                (UIntPtr)samples.Length,
                config,
                IntPtr.Zero,
                UIntPtr.Zero,
                out summary);
        }
        else
        {
            frames = vdc_vad_analyze_f32(
                ref MemoryMarshal.GetReference(samples),
                (UIntPtr)samples.Length,
                config,
                ref MemoryMarshal.GetReference(frameFlags),
                (UIntPtr)frameFlags.Length,
                out summary);
        }

        if (frames < 0)
        {
            throw new InvalidOperationException("Native vdc_vad_analyze_f32 failed.");
        }

        return summary;
    }

    internal static string NormalizeTranscriptNative(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var utf8 = Encoding.UTF8.GetBytes(text);
        return ConsumeBuffer(vdc_normalize_transcript(utf8, (UIntPtr)utf8.Length));
    }

    internal static string NormalizeTranscriptBatchNative(string nulSeparatedBatch)
    {
        if (string.IsNullOrEmpty(nulSeparatedBatch))
        {
            return string.Empty;
        }

        var utf8 = Encoding.UTF8.GetBytes(nulSeparatedBatch);
        return ConsumeBuffer(vdc_normalize_transcript_batch(utf8, (UIntPtr)utf8.Length));
    }

    private static string ConsumeBuffer(VdcBuf buf)
    {
        if (buf.Ptr == IntPtr.Zero || buf.Len == UIntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            var length = checked((int)buf.Len.ToUInt64());
            var managed = new byte[length];
            Marshal.Copy(buf.Ptr, managed, 0, length);
            return Encoding.UTF8.GetString(managed);
        }
        finally
        {
            vdc_free_buf(buf);
        }
    }
}
