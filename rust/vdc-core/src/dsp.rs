#![forbid(unsafe_code)]

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct VdcMeterResult {
    pub rms: f32,
    pub peak: f32,
    pub rms_dbfs: f32,
    pub zcr: f32,
    pub clipped_samples: u32,
}

const INV_PCM16_SCALE: f32 = 1.0 / 32768.0;
const MIN_DBFS: f32 = -120.0;

#[inline(always)]
fn sign_flag(v: f32) -> u32 {
    u32::from(v >= 0.0)
}

pub fn pcm16_to_f32_and_meter(
    pcm16_bytes: &[u8],
    gain: f32,
    out: &mut [f32],
) -> Result<(usize, VdcMeterResult), &'static str> {
    let sample_count = pcm16_bytes.len() / 2;
    if out.len() < sample_count {
        return Err("output buffer too small");
    }
    if sample_count == 0 {
        return Ok((
            0,
            VdcMeterResult {
                rms: 0.0,
                peak: 0.0,
                rms_dbfs: MIN_DBFS,
                zcr: 0.0,
                clipped_samples: 0,
            },
        ));
    }

    let safe_gain = if gain.is_finite() { gain } else { 1.0 };
    let scale = INV_PCM16_SCALE * safe_gain;

    // 4-way unrolled branchless accumulators to break FADD dependency chains and enable LLVM SIMD.
    let mut sum0: f64 = 0.0;
    let mut sum1: f64 = 0.0;
    let mut sum2: f64 = 0.0;
    let mut sum3: f64 = 0.0;
    let mut peak0: f32 = 0.0;
    let mut peak1: f32 = 0.0;
    let mut peak2: f32 = 0.0;
    let mut peak3: f32 = 0.0;
    let mut clipped: u32 = 0;
    let mut crossings: u32 = 0;

    let bytes = &pcm16_bytes[..sample_count * 2];
    let dst = &mut out[..sample_count];

    let first_raw = i16::from_le_bytes([bytes[0], bytes[1]]);
    let first_scaled = first_raw as f32 * scale;
    let mut prev_sign = sign_flag(first_scaled.clamp(-1.0, 1.0));

    let blocks = sample_count / 4;
    let main_samples = blocks * 4;
    let (byte_blocks, byte_rem) = bytes[..main_samples * 2].as_chunks::<8>();
    let (dst_blocks, dst_rem) = dst[..main_samples].as_chunks_mut::<4>();
    debug_assert!(byte_rem.is_empty() && dst_rem.is_empty());

    for (b8, d4) in byte_blocks.iter().zip(dst_blocks.iter_mut()) {
        let sc0 = i16::from_le_bytes([b8[0], b8[1]]) as f32 * scale;
        let sc1 = i16::from_le_bytes([b8[2], b8[3]]) as f32 * scale;
        let sc2 = i16::from_le_bytes([b8[4], b8[5]]) as f32 * scale;
        let sc3 = i16::from_le_bytes([b8[6], b8[7]]) as f32 * scale;

        clipped += u32::from(sc0.abs() > 1.0)
            + u32::from(sc1.abs() > 1.0)
            + u32::from(sc2.abs() > 1.0)
            + u32::from(sc3.abs() > 1.0);

        let s0 = sc0.clamp(-1.0, 1.0);
        let s1 = sc1.clamp(-1.0, 1.0);
        let s2 = sc2.clamp(-1.0, 1.0);
        let s3 = sc3.clamp(-1.0, 1.0);

        d4[0] = s0;
        d4[1] = s1;
        d4[2] = s2;
        d4[3] = s3;

        peak0 = peak0.max(s0.abs());
        peak1 = peak1.max(s1.abs());
        peak2 = peak2.max(s2.abs());
        peak3 = peak3.max(s3.abs());

        let f0 = s0 as f64;
        let f1 = s1 as f64;
        let f2 = s2 as f64;
        let f3 = s3 as f64;
        sum0 += f0 * f0;
        sum1 += f1 * f1;
        sum2 += f2 * f2;
        sum3 += f3 * f3;

        let g0 = sign_flag(s0);
        let g1 = sign_flag(s1);
        let g2 = sign_flag(s2);
        let g3 = sign_flag(s3);
        crossings += (g0 ^ prev_sign) + (g1 ^ g0) + (g2 ^ g1) + (g3 ^ g2);
        prev_sign = g3;
    }

    for i in main_samples..sample_count {
        let raw = i16::from_le_bytes([bytes[i * 2], bytes[i * 2 + 1]]);
        let scaled = raw as f32 * scale;
        clipped += u32::from(scaled.abs() > 1.0);
        let sample = scaled.clamp(-1.0, 1.0);
        dst[i] = sample;
        peak0 = peak0.max(sample.abs());
        let sd = sample as f64;
        sum0 += sd * sd;
        let g = sign_flag(sample);
        if i > 0 {
            crossings += g ^ prev_sign;
        }
        prev_sign = g;
    }

    let sum_sq = (sum0 + sum1) + (sum2 + sum3);
    let peak = peak0.max(peak1).max(peak2.max(peak3));
    let rms = (sum_sq / sample_count as f64).sqrt() as f32;
    let rms_dbfs = if rms > 1e-6 {
        (20.0 * (rms as f64).log10() as f32).max(MIN_DBFS)
    } else {
        MIN_DBFS
    };
    let zcr = if sample_count > 1 {
        crossings as f32 / (sample_count - 1) as f32
    } else {
        0.0
    };

    Ok((
        sample_count,
        VdcMeterResult {
            rms,
            peak,
            rms_dbfs,
            zcr,
            clipped_samples: clipped,
        },
    ))
}

pub fn f32_to_pcm16(samples: &[f32], gain: f32, out_bytes: &mut [u8]) -> Result<usize, &'static str> {
    let needed = samples.len().checked_mul(2).ok_or("size overflow")?;
    if out_bytes.len() < needed {
        return Err("output buffer too small");
    }
    let safe_gain = if gain.is_finite() { gain } else { 1.0 };

    let (dst_chunks, _) = out_bytes[..needed].as_chunks_mut::<2>();
    for (&s, dst2) in samples.iter().zip(dst_chunks.iter_mut()) {
        let v = if s.is_finite() {
            (s * safe_gain).clamp(-1.0, 1.0)
        } else {
            0.0
        };
        let quantized = (v * 32767.0).round() as i16;
        *dst2 = quantized.to_le_bytes();
    }
    Ok(needed)
}

pub fn resampled_len(input_len: usize, src_rate: u32, dst_rate: u32) -> usize {
    if input_len == 0 || src_rate == 0 || dst_rate == 0 {
        return 0;
    }
    if src_rate == dst_rate {
        return input_len;
    }
    let num = (input_len as u128) * (dst_rate as u128);
    let len = num.div_ceil(src_rate as u128) as usize;
    len.max(1)
}

#[inline(always)]
fn catmull_rom(p0: f32, p1: f32, p2: f32, p3: f32, t: f32) -> f32 {
    let a = -0.5 * p0 + 1.5 * p1 - 1.5 * p2 + 0.5 * p3;
    let b = p0 - 2.5 * p1 + 2.0 * p2 - 0.5 * p3;
    let c = -0.5 * p0 + 0.5 * p2;
    (((a * t + b) * t + c) * t + p1).clamp(-1.0, 1.0)
}

/// 4-tap Catmull-Rom cubic resampler for mono float32 audio.
/// Splits interior samples (zero bounds-clamping, zero libm floor calls) from boundary samples.
pub fn resample_f32(
    input: &[f32],
    src_rate: u32,
    dst_rate: u32,
    output: &mut [f32],
) -> Result<usize, &'static str> {
    if src_rate == 0 || dst_rate == 0 {
        return Err("sample rates must be non-zero");
    }
    if input.is_empty() {
        return Ok(0);
    }
    let out_len = resampled_len(input.len(), src_rate, dst_rate);
    if output.len() < out_len {
        return Err("output buffer too small");
    }
    if src_rate == dst_rate {
        output[..input.len()].copy_from_slice(input);
        return Ok(input.len());
    }

    let step = src_rate as f64 / dst_rate as f64;
    let in_len = input.len();
    let last_idx = (in_len - 1) as isize;
    let dst = &mut output[..out_len];

    // Fast path for exact integer decimation (e.g. 44.1kHz->16kHz = 3x, 32kHz->16kHz = 2x):
    // when step is an exact integer, t == 0.0 at every sample, so Catmull-Rom evaluates exactly to p1!
    if src_rate.is_multiple_of(dst_rate) {
        let stride = (src_rate / dst_rate) as usize;
        for (i, slot) in dst.iter_mut().enumerate() {
            let idx = (i * stride).min(in_len - 1);
            *slot = input[idx].clamp(-1.0, 1.0);
        }
        return Ok(out_len);
    }

    // Compute safe interior output range where 1 <= base and base + 2 < in_len (zero clamps, zero libm floor!)
    let interior_start = if in_len >= 4 {
        ((1.0 / step).ceil() as usize).min(out_len)
    } else {
        out_len
    };
    let interior_end = if in_len >= 4 {
        ((((in_len - 3) as f64) / step).floor() as usize).min(out_len)
    } else {
        0
    };

    // Leading boundary samples
    for (i, slot) in dst[..interior_start].iter_mut().enumerate() {
        let pos = i as f64 * step;
        let base = pos as isize;
        let t = (pos - base as f64) as f32;
        let p0 = input[(base - 1).clamp(0, last_idx) as usize];
        let p1 = input[base.clamp(0, last_idx) as usize];
        let p2 = input[(base + 1).clamp(0, last_idx) as usize];
        let p3 = input[(base + 2).clamp(0, last_idx) as usize];
        *slot = catmull_rom(p0, p1, p2, p3, t);
    }

    // Branchless interior hot loop (no floor() libm call, single slice check per sample)
    if interior_start < interior_end {
        for (offset, slot) in dst[interior_start..interior_end].iter_mut().enumerate() {
            let i = interior_start + offset;
            let pos = i as f64 * step;
            let base = pos as usize;
            let t = (pos - base as f64) as f32;
            let w = &input[base - 1..base + 3];
            *slot = catmull_rom(w[0], w[1], w[2], w[3], t);
        }
    }

    // Trailing boundary samples
    let tail_start = interior_start.max(interior_end);
    for (offset, slot) in dst[tail_start..].iter_mut().enumerate() {
        let i = tail_start + offset;
        let pos = i as f64 * step;
        let base = pos as isize;
        let t = (pos - base as f64) as f32;
        let p0 = input[(base - 1).clamp(0, last_idx) as usize];
        let p1 = input[base.clamp(0, last_idx) as usize];
        let p2 = input[(base + 1).clamp(0, last_idx) as usize];
        let p3 = input[(base + 2).clamp(0, last_idx) as usize];
        *slot = catmull_rom(p0, p1, p2, p3, t);
    }

    Ok(out_len)
}
