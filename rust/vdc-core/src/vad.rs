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
    u32::from(v < 0.0)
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

    let threshold = if config.energy_threshold.is_finite() {
        config.energy_threshold.max(0.0)
    } else {
        0.015
    };
    let zcr_min = if config.zcr_min.is_finite() {
        config.zcr_min
    } else {
        0.005
    };
    let zcr_max = if config.zcr_max.is_finite() {
        config.zcr_max
    } else {
        0.45
    };
    let hangover = config.hangover_frames;

    let inv_frame_len = 1.0f32 / frame_len as f32;
    let inv_zcr_denom = if frame_len > 1 {
        1.0f32 / (frame_len - 1) as f32
    } else {
        0.0
    };

    let mut speech_frames: u32 = 0;
    let mut max_frame_rms: f32 = 0.0;
    let mut hangover_remaining: u32 = 0;
    let mut flags_opt = out_flags;

    for (frame_idx, frame) in samples.chunks_exact(frame_len).enumerate() {
        let mut s0 = 0.0f32;
        let mut s1 = 0.0f32;
        let mut s2 = 0.0f32;
        let mut s3 = 0.0f32;
        let mut crossings: u32 = 0;
        let mut prev_sign = sign_bit(frame[0]);

        let (chunks, rem) = frame.as_chunks::<8>();
        for c in chunks {
            s0 += c[0] * c[0] + c[4] * c[4];
            s1 += c[1] * c[1] + c[5] * c[5];
            s2 += c[2] * c[2] + c[6] * c[6];
            s3 += c[3] * c[3] + c[7] * c[7];

            let g0 = sign_bit(c[0]);
            let g1 = sign_bit(c[1]);
            let g2 = sign_bit(c[2]);
            let g3 = sign_bit(c[3]);
            let g4 = sign_bit(c[4]);
            let g5 = sign_bit(c[5]);
            let g6 = sign_bit(c[6]);
            let g7 = sign_bit(c[7]);
            crossings += (g0 ^ prev_sign)
                + (g1 ^ g0)
                + (g2 ^ g1)
                + (g3 ^ g2)
                + (g4 ^ g3)
                + (g5 ^ g4)
                + (g6 ^ g5)
                + (g7 ^ g6);
            prev_sign = g7;
        }
        let main_len = chunks.len() * 8;
        for (idx, &v) in rem.iter().enumerate() {
            s0 += v * v;
            let g = sign_bit(v);
            if main_len + idx > 0 {
                crossings += g ^ prev_sign;
            }
            prev_sign = g;
        }

        let rms = (((s0 + s1) + (s2 + s3)) * inv_frame_len).sqrt();
        if rms > max_frame_rms {
            max_frame_rms = rms;
        }
        let zcr = crossings as f32 * inv_zcr_denom;
        let active = rms >= threshold && zcr >= zcr_min && zcr <= zcr_max;

        let is_speech = if active {
            hangover_remaining = hangover;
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
            flags[frame_idx] = u8::from(is_speech);
        }
    }

    let total_u32 = total_frames as u32;
    Ok(VdcVadSummary {
        total_frames: total_u32,
        speech_frames,
        speech_ratio: speech_frames as f32 / total_u32 as f32,
        max_frame_rms,
    })
}
