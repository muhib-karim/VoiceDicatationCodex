using System;
using VoiceDictationCodex.Core.Audio;
using VoiceDictationCodex.Core.Native;
using Xunit;

namespace VoiceDictationCodex.Core.Tests;

public class AudioDspParityTests
{
    private static float[] GenerateSpeechLikeSignal(int sampleRate, int sampleCount)
    {
        var signal = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            var t = i / (float)sampleRate;
            var env = (i / 3200) % 2 == 0 ? 0.35f : 0.001f;
            signal[i] = env * (
                (0.7f * MathF.Sin(2.0f * MathF.PI * 220.0f * t))
                + (0.3f * MathF.Sin(2.0f * MathF.PI * 660.0f * t)));
        }

        return signal;
    }

    [Fact]
    public void Pcm16AndFloat32Conversion_MatchesBetweenActiveBackendAndManagedFallback()
    {
        var original = GenerateSpeechLikeSignal(16000, 4800);
        var activePcm = new byte[original.Length * 2];
        var managedPcm = new byte[original.Length * 2];

        var activeBytes = AudioDspProcessor.Float32ToPcm16(original, activePcm, gain: 1.25f);
        var managedBytes = AudioDspProcessor.Float32ToPcm16Managed(original, managedPcm, gain: 1.25f);

        Assert.Equal(managedBytes, activeBytes);
        Assert.Equal(managedPcm, activePcm);

        var activeOut = new float[original.Length];
        var managedOut = new float[original.Length];

        var activeSamples = AudioDspProcessor.Pcm16ToFloat32AndMeter(activePcm, activeOut, out var activeMeter, gain: 1.1f);
        var managedSamples = AudioDspProcessor.Pcm16ToFloat32AndMeterManaged(activePcm, managedOut, out var managedMeter, gain: 1.1f);

        Assert.Equal(managedSamples, activeSamples);
        for (var i = 0; i < activeSamples; i++)
        {
            Assert.True(MathF.Abs(activeOut[i] - managedOut[i]) < 1e-6f, $"Sample mismatch at {i}");
        }

        Assert.True(MathF.Abs(activeMeter.Rms - managedMeter.Rms) < 1e-5f);
        Assert.True(MathF.Abs(activeMeter.Peak - managedMeter.Peak) < 1e-5f);
        Assert.True(MathF.Abs(activeMeter.RmsDbfs - managedMeter.RmsDbfs) < 1e-4f);
        Assert.True(MathF.Abs(activeMeter.Zcr - managedMeter.Zcr) < 1e-6f);
        Assert.Equal(managedMeter.ClippedSamples, activeMeter.ClippedSamples);
    }

    [Fact]
    public void Pcm16Meter_ClampsAndCountsClippedSamples()
    {
        var input = new float[] { 0.9f, -0.9f, 0.2f, -0.2f };
        var pcm = new byte[input.Length * 2];
        AudioDspProcessor.Float32ToPcm16(input, pcm);

        var decoded = new float[input.Length];
        AudioDspProcessor.Pcm16ToFloat32AndMeter(pcm, decoded, out var meter, gain: 2.0f);

        Assert.Equal(1.0f, decoded[0]);
        Assert.Equal(-1.0f, decoded[1]);
        Assert.Equal(2u, meter.ClippedSamples);
        Assert.Equal(1.0f, meter.Peak);
    }

    [Theory]
    [InlineData(48000, 16000, 4800)]
    [InlineData(44100, 16000, 4410)]
    [InlineData(16000, 16000, 1600)]
    [InlineData(8000, 16000, 800)]
    public void CubicResampler_MatchesBetweenActiveBackendAndManagedFallback(int srcRate, int dstRate, int inputLen)
    {
        var input = GenerateSpeechLikeSignal(srcRate, inputLen);
        var outLen = AudioDspProcessor.GetResampledLength(inputLen, srcRate, dstRate);
        var activeOut = new float[outLen];
        var managedOut = new float[outLen];

        var nActive = AudioDspProcessor.ResampleFloat32(input, srcRate, dstRate, activeOut);
        var nManaged = AudioDspProcessor.ResampleFloat32Managed(input, srcRate, dstRate, managedOut, outLen);

        Assert.Equal(nManaged, nActive);
        for (var i = 0; i < nActive; i++)
        {
            Assert.True(MathF.Abs(activeOut[i] - managedOut[i]) < 1e-5f, $"Resample mismatch at {i}: {activeOut[i]} vs {managedOut[i]}");
        }
    }

    [Fact]
    public void VadAnalyze_ProducesExactFrameFlagsAndSummaryParity()
    {
        var audio = GenerateSpeechLikeSignal(16000, 320 * 60);
        var cfg = VdcVadConfig.Default;
        var activeFlags = new byte[60];
        var managedFlags = new byte[60];

        var activeSummary = AudioDspProcessor.AnalyzeVad(audio, cfg, activeFlags);
        var managedSummary = AudioDspProcessor.AnalyzeVadManaged(audio, cfg, managedFlags);

        Assert.Equal(managedSummary.TotalFrames, activeSummary.TotalFrames);
        Assert.Equal(managedSummary.SpeechFrames, activeSummary.SpeechFrames);
        Assert.True(MathF.Abs(activeSummary.SpeechRatio - managedSummary.SpeechRatio) < 1e-6f);
        Assert.True(MathF.Abs(activeSummary.MaxFrameRms - managedSummary.MaxFrameRms) < 1e-5f);
        Assert.Equal(managedFlags, activeFlags);
        Assert.True(activeSummary.SpeechFrames > 0 && activeSummary.SpeechFrames < activeSummary.TotalFrames);
    }

    [Fact]
    public void PcmChunkBuffer_CapsAtMaxBytesAndRoundTripsCleanly()
    {
        using var buf = new PcmChunkBuffer(maxBytes: 100000);
        var chunk = new byte[40000];
        for (var i = 0; i < chunk.Length; i++)
        {
            chunk[i] = (byte)(i % 251);
        }

        Assert.Equal(40000, buf.Write(chunk));
        Assert.Equal(40000, buf.Write(chunk));
        Assert.Equal(20000, buf.Write(chunk));
        Assert.Equal(0, buf.Write(chunk));
        Assert.Equal(100000, buf.Length);

        var full = buf.ToArray();
        Assert.Equal(100000, full.Length);
        Assert.Equal(chunk, full[..40000]);
        Assert.Equal(chunk, full[40000..80000]);
        Assert.Equal(chunk[..20000], full[80000..100000]);
    }

    [Fact]
    public void NativeBridge_HonorsDisableEnvironmentVariable()
    {
        if (VdcNativeBridge.IsRustDisabled)
        {
            Assert.False(VdcNativeBridge.IsRustActive);
        }
        else if (VdcNativeBridge.IsLibraryLoaded)
        {
            Assert.True(VdcNativeBridge.IsRustActive);
            Assert.Equal(1u, VdcNativeBridge.AbiVersion);
        }
    }
}
