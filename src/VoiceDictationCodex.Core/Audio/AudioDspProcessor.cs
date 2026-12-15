using System;
using System.Buffers.Binary;
using VoiceDictationCodex.Core.Native;

namespace VoiceDictationCodex.Core.Audio;

/// <summary>
/// High-performance audio DSP primitives (PCM16/float32 conversion, metering, Catmull-Rom resampling,
/// and Energy+ZCR Voice Activity Detection) backed by native fat-LTO Rust with a 100%-parity pure-C# fallback.
/// </summary>
public static class AudioDspProcessor
{
    private const float InvPcm16Scale = 1.0f / 32768.0f;
    private const float MinDbfs = -120.0f;

    public static int GetResampledLength(int inputLength, int srcRate, int dstRate)
    {
        if (inputLength <= 0 || srcRate <= 0 || dstRate <= 0)
        {
            return 0;
        }

        if (srcRate == dstRate)
        {
            return inputLength;
        }

        var num = (long)inputLength * dstRate;
        var len = (int)((num + srcRate - 1) / srcRate);
        return Math.Max(1, len);
    }

    public static int Pcm16ToFloat32AndMeter(
        ReadOnlySpan<byte> pcm16Bytes,
        Span<float> destination,
        out VdcMeterResult meter,
        float gain = 1.0f)
    {
        var sampleCount = pcm16Bytes.Length / 2;
        if (destination.Length < sampleCount)
        {
            throw new ArgumentException("Destination buffer is smaller than the number of PCM16 samples.", nameof(destination));
        }

        if (VdcNativeBridge.IsRustActive)
        {
            return VdcNativeBridge.Pcm16ToFloat32AndMeterNative(pcm16Bytes, gain, destination, out meter);
        }

        return Pcm16ToFloat32AndMeterManaged(pcm16Bytes, destination, out meter, gain);
    }

    public static int Float32ToPcm16(
        ReadOnlySpan<float> samples,
        Span<byte> destinationBytes,
        float gain = 1.0f)
    {
        var requiredBytes = checked(samples.Length * 2);
        if (destinationBytes.Length < requiredBytes)
        {
            throw new ArgumentException("Destination byte buffer is smaller than 2 * samples.Length.", nameof(destinationBytes));
        }

        if (VdcNativeBridge.IsRustActive)
        {
            return VdcNativeBridge.Float32ToPcm16Native(samples, gain, destinationBytes);
        }

        return Float32ToPcm16Managed(samples, destinationBytes, gain);
    }

    public static int ResampleFloat32(
        ReadOnlySpan<float> input,
        int srcRate,
        int dstRate,
        Span<float> output)
    {
        if (srcRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(srcRate), "Source sample rate must be positive.");
        }

        if (dstRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dstRate), "Destination sample rate must be positive.");
        }

        if (input.IsEmpty)
        {
            return 0;
        }

        var outLen = GetResampledLength(input.Length, srcRate, dstRate);
        if (output.Length < outLen)
        {
            throw new ArgumentException("Output buffer is smaller than the required resampled length.", nameof(output));
        }

        if (VdcNativeBridge.IsRustActive)
        {
            return VdcNativeBridge.ResampleFloat32Native(input, srcRate, dstRate, output);
        }

        return ResampleFloat32Managed(input, srcRate, dstRate, output, outLen);
    }

    public static VdcVadSummary AnalyzeVad(
        ReadOnlySpan<float> samples,
        VdcVadConfig config,
        Span<byte> frameFlags = default)
    {
        if (config.FrameSamples == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "FrameSamples must be greater than zero.");
        }

        var totalFrames = samples.Length / (int)config.FrameSamples;
        if (!frameFlags.IsEmpty && frameFlags.Length < totalFrames)
        {
            throw new ArgumentException("Frame flags buffer is smaller than the frame count.", nameof(frameFlags));
        }

        if (VdcNativeBridge.IsRustActive)
        {
            return VdcNativeBridge.AnalyzeVadNative(samples, config, frameFlags);
        }

        return AnalyzeVadManaged(samples, config, frameFlags);
    }

    internal static int Pcm16ToFloat32AndMeterManaged(
        ReadOnlySpan<byte> pcm16Bytes,
        Span<float> destination,
        out VdcMeterResult meter,
        float gain = 1.0f)
    {
        var sampleCount = pcm16Bytes.Length / 2;
        if (sampleCount == 0)
        {
            meter = new VdcMeterResult
            {
                Rms = 0.0f,
                Peak = 0.0f,
                RmsDbfs = MinDbfs,
                Zcr = 0.0f,
                ClippedSamples = 0
            };
            return 0;
        }

        var safeGain = float.IsFinite(gain) ? gain : 1.0f;
        double sumSq = 0.0;
        float peak = 0.0f;
        uint clipped = 0;
        uint crossings = 0;
        var prevPos = false;

        for (var i = 0; i < sampleCount; i++)
        {
            var raw = BinaryPrimitives.ReadInt16LittleEndian(pcm16Bytes.Slice(i * 2, 2));
            var scaled = (raw * InvPcm16Scale) * safeGain;
            float sample;
            if (scaled > 1.0f)
            {
                clipped++;
                sample = 1.0f;
            }
            else if (scaled < -1.0f)
            {
                clipped++;
                sample = -1.0f;
            }
            else
            {
                sample = scaled;
            }

            destination[i] = sample;

            var abs = MathF.Abs(sample);
            if (abs > peak)
            {
                peak = abs;
            }

            double sd = sample;
            sumSq += sd * sd;

            var curPos = sample >= 0.0f;
            if (i > 0 && curPos != prevPos)
            {
                crossings++;
            }

            prevPos = curPos;
        }

        var rms = (float)Math.Sqrt(sumSq / sampleCount);
        var dbfs = rms > 1e-6f ? MathF.Max((float)(20.0 * Math.Log10(rms)), MinDbfs) : MinDbfs;
        var zcr = sampleCount > 1 ? crossings / (float)(sampleCount - 1) : 0.0f;

        meter = new VdcMeterResult
        {
            Rms = rms,
            Peak = peak,
            RmsDbfs = dbfs,
            Zcr = zcr,
            ClippedSamples = clipped
        };
        return sampleCount;
    }

    internal static int Float32ToPcm16Managed(ReadOnlySpan<float> samples, Span<byte> destinationBytes, float gain = 1.0f)
    {
        var safeGain = float.IsFinite(gain) ? gain : 1.0f;
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            var v = float.IsFinite(s) ? Math.Clamp(s * safeGain, -1.0f, 1.0f) : 0.0f;
            var quantized = (short)MathF.Round(v * 32767.0f, MidpointRounding.AwayFromZero);
            BinaryPrimitives.WriteInt16LittleEndian(destinationBytes.Slice(i * 2, 2), quantized);
        }

        return samples.Length * 2;
    }

    internal static int ResampleFloat32Managed(
        ReadOnlySpan<float> input,
        int srcRate,
        int dstRate,
        Span<float> output,
        int outLen)
    {
        if (srcRate == dstRate)
        {
            input.CopyTo(output);
            return input.Length;
        }

        var step = (double)srcRate / dstRate;
        var lastIdx = input.Length - 1;

        for (var i = 0; i < outLen; i++)
        {
            var pos = i * step;
            var b = (int)Math.Floor(pos);
            var t = (float)(pos - b);

            var p0 = input[Math.Clamp(b - 1, 0, lastIdx)];
            var p1 = input[Math.Clamp(b, 0, lastIdx)];
            var p2 = input[Math.Clamp(b + 1, 0, lastIdx)];
            var p3 = input[Math.Clamp(b + 2, 0, lastIdx)];

            var t2 = t * t;
            var t3 = t2 * t;
            var val = 0.5f * (
                (2.0f * p1)
                + ((-p0 + p2) * t)
                + (((2.0f * p0) - (5.0f * p1) + (4.0f * p2) - p3) * t2)
                + ((-p0 + (3.0f * p1) - (3.0f * p2) + p3) * t3));
            output[i] = Math.Clamp(val, -1.0f, 1.0f);
        }

        return outLen;
    }

    internal static VdcVadSummary AnalyzeVadManaged(
        ReadOnlySpan<float> samples,
        VdcVadConfig config,
        Span<byte> frameFlags)
    {
        var frameLen = (int)config.FrameSamples;
        var totalFrames = samples.Length / frameLen;
        if (totalFrames == 0)
        {
            return default;
        }

        uint hangover = 0;
        uint speechFrames = 0;
        float maxRms = 0.0f;

        for (var f = 0; f < totalFrames; f++)
        {
            var frame = samples.Slice(f * frameLen, frameLen);
            double sumSq = 0.0;
            uint crossings = 0;
            var prevPos = frame[0] >= 0.0f;

            for (var i = 0; i < frameLen; i++)
            {
                var s = frame[i];
                double sd = s;
                sumSq += sd * sd;
                var curPos = s >= 0.0f;
                if (i > 0 && curPos != prevPos)
                {
                    crossings++;
                }

                prevPos = curPos;
            }

            var rms = (float)Math.Sqrt(sumSq / frameLen);
            if (rms > maxRms)
            {
                maxRms = rms;
            }

            var zcr = frameLen > 1 ? crossings / (float)(frameLen - 1) : 0.0f;
            var rawSpeech = rms >= config.EnergyThreshold && zcr >= config.ZcrMin && zcr <= config.ZcrMax;
            bool isSpeech;
            if (rawSpeech)
            {
                hangover = config.HangoverFrames;
                isSpeech = true;
            }
            else if (hangover > 0)
            {
                hangover--;
                isSpeech = true;
            }
            else
            {
                isSpeech = false;
            }

            if (isSpeech)
            {
                speechFrames++;
            }

            if (!frameFlags.IsEmpty)
            {
                frameFlags[f] = isSpeech ? (byte)1 : (byte)0;
            }
        }

        return new VdcVadSummary
        {
            TotalFrames = (uint)totalFrames,
            SpeechFrames = speechFrames,
            SpeechRatio = speechFrames / (float)totalFrames,
            MaxFrameRms = maxRms
        };
    }
}
