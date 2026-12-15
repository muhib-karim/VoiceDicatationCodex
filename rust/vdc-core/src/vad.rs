#![forbid(unsafe_code)]

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct VdcVadConfig {
    pub energy_threshold: f32,
    pub zcr_min: f32,
    pub zcr_max: f32,
    pub frame_samples: u32,
    pub hangover_frames: u32,
}

impl Default for VdcVadConfig {
    fn default() -> Self {
        Self {
            energy_threshold: 0.015,
            zcr_min: 0.005,
            zcr_max: 0.45,
            frame_samples: 320, // 20 ms at 16 kHz
            hangover_frames: 5,
        }
    }
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct VdcVadSummary {
    pub total_frames: u32,
    pub speech_frames: u32,
    pub speech_ratio: f32,
    pub max_frame_rms: f32,
}

#[inline(always)]
fn sign_bit(v: f32) -> u32 {
    u32::from(v >= 0.0)
}

pub fn analyze_vad_f32(
    samples: &[f32],
    config: VdcVadConfig,
    out_flags: Option<&mut [u8]>,
) -> Result<VdcVadSummary, &'static str> {
    let frame_len = config.frame_samples as usize;
    if frame_len == 0 {
        return Err("frame_samples must be > 0");
    }
    let total_frames = samples.len() / frame_len;
    if total_frames == 0 {
        return Ok(VdcVadSummary::default());
    }
    if let Some(ref flags) = out_flags {
        if flags.len() < total_frames {
            return Err("out_flags buffer too small");
        }
    }

    let mut flags_opt = out_flags;
    let mut hangover_remaining: u32 = 0;
    let mut speech_frames: u32 = 0;
    let mut max_rms: f32 = 0.0;
    let inv_frame_len = 1.0 / frame_len as f64;
    let inv_zcr_denom = if frame_len > 1 {
        1.0 / (frame_len - 1) as f32
    } else {
        0.0
    };

    for f in 0..total_frames {
        let frame = &samples[f * frame_len..(f + 1) * frame_len];
        let mut s0: f64 = 0.0;
        let mut s1: f64 = 0.0;
        let mut s2: f64 = 0.0;
        let mut s3: f64 = 0.0;
        let mut crossings: u32 = 0;
        let mut prev_sign = sign_bit(frame[0]);

        let (chunks4, rem) = frame.as_chunks::<4>();
        for &[a, b, c, d] in chunks4 {
            let fa = a as f64;
            let fb = b as f64;
            let fc = c as f64;
            let fd = d as f64;
            s0 += fa * fa;
            s1 += fb * fb;
            s2 += fc * fc;
            s3 += fd * fd;

            let ga = sign_bit(a);
            let gb = sign_bit(b);
            let gc = sign_bit(c);
            let gd = sign_bit(d);
            crossings += (ga ^ prev_sign) + (gb ^ ga) + (gc ^ gb) + (gd ^ gc);
            prev_sign = gd;
        }
        for &v in rem {
            let fv = v as f64;
            s0 += fv * fv;
            let g = sign_bit(v);
            crossings += g ^ prev_sign;
            prev_sign = g;
        }

        let rms = (((s0 + s1) + (s2 + s3)) * inv_frame_len).sqrt() as f32;
        if rms > max_rms {
            max_rms = rms;
        }
        let zcr = crossings as f32 * inv_zcr_denom;

        let raw_speech =
            rms >= config.energy_threshold && zcr >= config.zcr_min && zcr <= config.zcr_max;
        let is_speech = if raw_speech {
            hangover_remaining = config.hangover_frames;
            true
        } else if hangover_remaining > 0 {
            hangover_remaining -= 1;
            true
        } else {
            false
        };

        if is_speech {
            speech_frames += 1;
        }
        if let Some(ref mut flags) = flags_opt {
            flags[f] = u8::from(is_speech);
        }
    }

    Ok(VdcVadSummary {
        total_frames: total_frames as u32,
        speech_frames,
        speech_ratio: speech_frames as f32 / total_frames as f32,
        max_frame_rms: max_rms,
    })
}
