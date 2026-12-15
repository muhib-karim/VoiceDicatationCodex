using System;
using System.Collections.Generic;
using System.Diagnostics;
using VoiceDictationCodex.Core.Audio;
using VoiceDictationCodex.Core.Native;
using VoiceDictationCodex.Core.Text;

namespace VoiceDictationCodex.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        Environment.SetEnvironmentVariable(VdcNativeBridge.DisableEnvVar, null);
        if (!VdcNativeBridge.IsRustActive)
        {
            Console.Error.WriteLine("ERROR: Rust native library libvdc_core was not loaded. Build with: (cd rust/vdc-core && cargo build --release)");
            return 1;
        }

        Console.WriteLine("VoiceDictationCodex Rust (vdc-core) vs Pure-C# Benchmark");
        Console.WriteLine($"Library: {VdcNativeBridge.ResolvedLibraryPath} (ABI v{VdcNativeBridge.AbiVersion})");
        Console.WriteLine($".NET: {Environment.Version}");
        Console.WriteLine();

        // Build representative 30-second audio & 2,000-utterance transcript workloads
        const int sr16 = 16000;
        const int sr44 = 44100;
        const int seconds = 30;
        var f32_16k = new float[sr16 * seconds]; // 480,000 samples (30s @ 16kHz)
        var f32_44k = new float[sr44 * 10];      // 441,000 samples (10s @ 44.1kHz)
        for (var i = 0; i < f32_16k.Length; i++)
        {
            var env = (i / 3200) % 2 == 0 ? 0.35f : 0.001f;
            f32_16k[i] = env * MathF.Sin(2.0f * MathF.PI * 330.0f * i / sr16);
        }

        for (var i = 0; i < f32_44k.Length; i++)
        {
            f32_44k[i] = 0.4f * MathF.Sin(2.0f * MathF.PI * 440.0f * i / sr44);
        }

        var pcm16Bytes = new byte[f32_16k.Length * 2];
        AudioDspProcessor.Float32ToPcm16(f32_16k, pcm16Bytes);
        var decodedBuf = new float[f32_16k.Length];
        var resampledLen = AudioDspProcessor.GetResampledLength(f32_44k.Length, sr44, sr16);
        var resampledBuf = new float[resampledLen];
        var vadCfg = VdcVadConfig.Default;
        var vadFlags = new byte[f32_16k.Length / (int)vadCfg.FrameSamples];

        var sampleUtterances = new[]
        {
            "[00:00.000 --> 00:03.200] [BLANK_AUDIO] hello team comma i think this release is ready period",
            "new paragraph please review the audio pipeline colon vad comma resampling comma and export exclamation mark",
            "first draft period ignore that scratch that final version is verified question mark",
            "(inaudible) [MUSIC] i've benchmarked the native rust accelerator new line zero regressions found full stop",
            "action items colon verify checksums semicolon run offline tests period"
        };
        var utteranceBatch = new List<string>(2000);
        for (var i = 0; i < 400; i++)
        {
            utteranceBatch.AddRange(sampleUtterances);
        }

        // Strict Parity Assertions FIRST
        var rustDecoded = new float[f32_16k.Length];
        var csDecoded = new float[f32_16k.Length];
        var rustResampled = new float[resampledLen];
        var csResampled = new float[resampledLen];
        var rustFlags = new byte[vadFlags.Length];
        var csFlags = new byte[vadFlags.Length];

        Environment.SetEnvironmentVariable(VdcNativeBridge.DisableEnvVar, null);
        AudioDspProcessor.Pcm16ToFloat32AndMeter(pcm16Bytes, rustDecoded, out var rustMeter, 1.05f);
        AudioDspProcessor.ResampleFloat32(f32_44k, sr44, sr16, rustResampled);
        var rustVad = AudioDspProcessor.AnalyzeVad(f32_16k, vadCfg, rustFlags);
        var rustNorm = TranscriptProcessor.NormalizeBatch(sampleUtterances);

        Environment.SetEnvironmentVariable(VdcNativeBridge.DisableEnvVar, "1");
        AudioDspProcessor.Pcm16ToFloat32AndMeter(pcm16Bytes, csDecoded, out var csMeter, 1.05f);
        AudioDspProcessor.ResampleFloat32(f32_44k, sr44, sr16, csResampled);
        var csVad = AudioDspProcessor.AnalyzeVad(f32_16k, vadCfg, csFlags);
        var csNorm = TranscriptProcessor.NormalizeBatch(sampleUtterances);

        if (MathF.Abs(rustMeter.Rms - csMeter.Rms) > 1e-5f || rustMeter.ClippedSamples != csMeter.ClippedSamples)
        {
            throw new InvalidOperationException("PCM16 meter parity mismatch!");
        }

        for (var i = 0; i < rustResampled.Length; i += 97)
        {
            if (MathF.Abs(rustResampled[i] - csResampled[i]) > 1e-5f)
            {
                throw new InvalidOperationException($"Resampler parity mismatch at {i}!");
            }
        }

        if (rustVad.SpeechFrames != csVad.SpeechFrames || !rustFlags.AsSpan().SequenceEqual(csFlags))
        {
            throw new InvalidOperationException("VAD parity mismatch!");
        }

        for (var i = 0; i < sampleUtterances.Length; i++)
        {
            if (!string.Equals(rustNorm[i], csNorm[i], StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Transcript parity mismatch at {i}: '{rustNorm[i]}' vs '{csNorm[i]}'");
            }
        }

        Console.WriteLine("Parity assertions: 100% PASS across PCM16+Meter, Cubic Resampler, Energy+ZCR VAD, and Transcript Normalization.");
        Console.WriteLine();
        Console.WriteLine($"{"Workload",-48} {"Pure C# (ms)",14} {"Rust (ms)",12} {"Speedup",10}");
        Console.WriteLine(new string('-', 88));

        RunCase("PCM16->F32 + RMS/Peak/ZCR Meter (30s @ 16kHz)", () =>
        {
            for (var k = 0; k < 20; k++)
            {
                AudioDspProcessor.Pcm16ToFloat32AndMeter(pcm16Bytes, decodedBuf, out _, 1.05f);
            }
        });

        RunCase("Cubic Resampler 44.1kHz->16kHz (10s audio, x10)", () =>
        {
            for (var k = 0; k < 10; k++)
            {
                AudioDspProcessor.ResampleFloat32(f32_44k, sr44, sr16, resampledBuf);
            }
        });

        RunCase("Energy+ZCR VAD (30s @ 16kHz, 1,500 frames x20)", () =>
        {
            for (var k = 0; k < 20; k++)
            {
                AudioDspProcessor.AnalyzeVad(f32_16k, vadCfg, vadFlags);
            }
        });

        RunCase("Transcript & Voice-Command Batch (2,000 lines)", () =>
        {
            _ = TranscriptProcessor.NormalizeBatch(utteranceBatch);
        });

        Environment.SetEnvironmentVariable(VdcNativeBridge.DisableEnvVar, null);
        return 0;
    }

    private static void RunCase(string name, Action action)
    {
        Environment.SetEnvironmentVariable(VdcNativeBridge.DisableEnvVar, "1");
        var csMs = MeasureMedianMs(action);

        Environment.SetEnvironmentVariable(VdcNativeBridge.DisableEnvVar, null);
        var rustMs = MeasureMedianMs(action);

        var speedup = csMs / Math.Max(rustMs, 0.001);
        Console.WriteLine($"{name,-48} {csMs,14:F3} {rustMs,12:F3} {speedup,9:F2}x");
    }

    private static double MeasureMedianMs(Action action, int warmup = 2, int runs = 7)
    {
        for (var w = 0; w < warmup; w++)
        {
            action();
        }

        var samples = new double[runs];
        var sw = new Stopwatch();
        for (var r = 0; r < runs; r++)
        {
            sw.Restart();
            action();
            sw.Stop();
            samples[r] = sw.Elapsed.TotalMilliseconds;
        }

        Array.Sort(samples);
        return samples[runs / 2];
    }
}
