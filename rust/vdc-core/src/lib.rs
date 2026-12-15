pub mod dsp;
pub mod ffi;
pub mod transcript;
pub mod vad;

#[cfg(test)]
mod tests {
    use super::*;
    use std::f32::consts::PI;

    #[test]
    fn pcm16_roundtrip_and_metering() {
        let samples: Vec<f32> = (0..1600)
            .map(|i| 0.5 * (2.0 * PI * 440.0 * i as f32 / 16000.0).sin())
            .collect();
        let mut pcm = vec![0u8; samples.len() * 2];
        let bytes = dsp::f32_to_pcm16(&samples, 1.0, &mut pcm).unwrap();
        assert_eq!(bytes, samples.len() * 2);

        let mut recovered = vec![0f32; samples.len()];
        let (n, meter) = dsp::pcm16_to_f32_and_meter(&pcm, 1.0, &mut recovered).unwrap();
        assert_eq!(n, samples.len());
        assert!((meter.peak - 0.5).abs() < 0.01);
        assert!((meter.rms - (0.5 / 2.0_f32.sqrt())).abs() < 0.01);
        assert_eq!(meter.clipped_samples, 0);
        assert!(meter.zcr > 0.04 && meter.zcr < 0.07);
    }

    #[test]
    fn cubic_resampler_48k_to_16k_preserves_sine_energy() {
        let src_rate = 48000u32;
        let dst_rate = 16000u32;
        let input: Vec<f32> = (0..4800)
            .map(|i| 0.6 * (2.0 * PI * 300.0 * i as f32 / src_rate as f32).sin())
            .collect();
        let expected_len = dsp::resampled_len(input.len(), src_rate, dst_rate);
        assert_eq!(expected_len, 1600);
        let mut out = vec![0f32; expected_len];
        let written = dsp::resample_f32(&input, src_rate, dst_rate, &mut out).unwrap();
        assert_eq!(written, 1600);
        let rms: f32 = (out.iter().map(|&x| (x as f64) * (x as f64)).sum::<f64>()
            / out.len() as f64)
            .sqrt() as f32;
        assert!((rms - (0.6 / 2.0_f32.sqrt())).abs() < 0.02);
    }

    #[test]
    fn vad_distinguishes_silence_from_speech_with_hangover() {
        let mut audio = vec![0.0f32; 320 * 20];
        // Frames 5..10 contain voiced 440 Hz tone
        for (i, slot) in audio.iter_mut().enumerate().take(320 * 10).skip(320 * 5) {
            *slot = 0.25 * (2.0 * PI * 440.0 * i as f32 / 16000.0).sin();
        }
        let cfg = vad::VdcVadConfig {
            energy_threshold: 0.02,
            zcr_min: 0.01,
            zcr_max: 0.40,
            frame_samples: 320,
            hangover_frames: 2,
        };
        let mut flags = vec![0u8; 20];
        let summary = vad::analyze_vad_f32(&audio, cfg, Some(&mut flags)).unwrap();
        assert_eq!(summary.total_frames, 20);
        assert_eq!(summary.speech_frames, 7); // 5 active + 2 hangover
        assert_eq!(flags[0..5], [0, 0, 0, 0, 0]);
        assert_eq!(flags[5..12], [1, 1, 1, 1, 1, 1, 1]);
        assert_eq!(flags[12..20], [0, 0, 0, 0, 0, 0, 0, 0]);
    }

    #[test]
    fn transcript_normalization_and_voice_commands() {
        let raw = "[00:00.000 --> 00:02.000] [BLANK_AUDIO] hello world comma i think this works period new paragraph second line question mark";
        let norm = transcript::normalize_transcript(raw);
        assert_eq!(norm, "Hello world, I think this works.\n\nSecond line?");

        let scratched = "first sentence period wrong idea scratch that right idea exclamation mark";
        assert_eq!(
            transcript::normalize_transcript(scratched),
            "First sentence. Right idea!"
        );
    }

    #[test]
    fn ffi_abi_and_null_guards() {
        assert_eq!(ffi::vdc_abi_version(), 1);
        assert_eq!(
            unsafe { ffi::vdc_pcm16_to_f32_meter(std::ptr::null(), 4, 1.0, std::ptr::null_mut(), 0, std::ptr::null_mut()) },
            -1
        );
        ffi::vdc_free_buf(ffi::VdcBuf { ptr: std::ptr::null_mut(), len: 0 });
    }

    #[test]
    fn pcm16_clipping_and_empty_slices() {
        let mut out = [0.0f32; 4];
        let (n0, m0) = dsp::pcm16_to_f32_and_meter(&[], 1.0, &mut out).unwrap();
        assert_eq!(n0, 0);
        assert_eq!(m0.clipped_samples, 0);
        assert_eq!(m0.rms_dbfs, -120.0);

        let loud = [0.95f32, -0.95f32, 0.25f32, -0.25f32];
        let mut pcm = [0u8; 8];
        dsp::f32_to_pcm16(&loud, 1.0, &mut pcm).unwrap();
        let (n, m) = dsp::pcm16_to_f32_and_meter(&pcm, 2.0, &mut out).unwrap();
        assert_eq!(n, 4);
        assert_eq!(m.clipped_samples, 2);
        assert_eq!(out[0], 1.0);
        assert_eq!(out[1], -1.0);
    }

    #[test]
    fn transcript_batch_handles_empty_and_multiple_commands() {
        let batch = "[BLANK_AUDIO] hello world period\0new line test comma i'm ready question mark\0   ";
        let out = transcript::normalize_transcript_batch(batch);
        let parts: Vec<&str> = out.split('\0').collect();
        assert_eq!(parts, vec!["Hello world.", "Test, I'm ready?", ""]);
    }

    #[test]
    fn vad_rejects_zero_frame_size_and_handles_silence() {
        let silence = vec![0.0f32; 640];
        let bad_cfg = vad::VdcVadConfig { frame_samples: 0, ..Default::default() };
        assert!(vad::analyze_vad_f32(&silence, bad_cfg, None).is_err());

        let summary = vad::analyze_vad_f32(&silence, vad::VdcVadConfig::default(), None).unwrap();
        assert_eq!(summary.total_frames, 2);
        assert_eq!(summary.speech_frames, 0);
        assert_eq!(summary.speech_ratio, 0.0);
    }
}
