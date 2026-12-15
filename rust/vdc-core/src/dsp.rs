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
const POLYPHASE_LUT_MAX_Q: usize = 1024;

#[inline(always)]
#[allow(clippy::manual_clamp)]
fn clamp_unit(v: f32) -> f32 {
    if v > 1.0 {
        1.0
    } else if v < -1.0 {
        -1.0
    } else {
        v
    }
}

#[inline(always)]
fn fast_max(a: f32, b: f32) -> f32 {
    if a > b {
        a
    } else {
        b
    }
}

#[inline(always)]
fn sign_bit_nonneg_scale(v: f32) -> u32 {
    // When scale >= 0, i16 * scale never produces -0.0f32, so bit 31 is 1 iff v < 0.0.
    v.to_bits() >> 31
}

#[inline(always)]
fn sign_bit_general(v: f32) -> u32 {
    u32::from(v < 0.0)
}

#[inline(always)]
fn gcd_u32(mut a: u32, mut b: u32) -> u32 {
    while b != 0 {
        let r = a % b;
        a = b;
        b = r;
    }
    a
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
    let nonneg_scale = scale >= 0.0;

    let bytes = &pcm16_bytes[..sample_count * 2];
    let dst = &mut out[..sample_count];

    let first_raw = i16::from_le_bytes([bytes[0], bytes[1]]);
    let first_sample = clamp_unit(first_raw as f32 * scale);
    let mut prev_sign = if nonneg_scale {
        sign_bit_nonneg_scale(first_sample)
    } else {
        sign_bit_general(first_sample)
    };

    let mut sum_sq: f64 = 0.0;
    let mut peak: f32 = 0.0;
    let mut clipped: u32 = 0;
    let mut crossings: u32 = 0;

    // Process in 256-sample tiles so inner loops stay in pure f32 (LLVM auto-vectorizes to SSE/AVX)
    // while outer f64 accumulation preserves full precision over arbitrarily long recordings.
    const TILE_SAMPLES: usize = 256;
    const TILE_BYTES: usize = TILE_SAMPLES * 2;

    let (tile_bytes, rem_bytes) = bytes.as_chunks::<TILE_BYTES>();
    let (tile_dst, rem_dst) = dst.as_chunks_mut::<TILE_SAMPLES>();

    if nonneg_scale {
        for (tb, td) in tile_bytes.iter().zip(tile_dst.iter_mut()) {
            let (b_chunks, _) = tb.as_chunks::<16>();
            let (d_chunks, _) = td.as_chunks_mut::<8>();

            let mut s0 = 0.0f32;
            let mut s1 = 0.0f32;
            let mut s2 = 0.0f32;
            let mut s3 = 0.0f32;
            let mut p0 = 0.0f32;
            let mut p1 = 0.0f32;
            let mut p2 = 0.0f32;
            let mut p3 = 0.0f32;
            let mut tile_clipped: u32 = 0;
            let mut tile_crossings: u32 = 0;

            for (b16, d8) in b_chunks.iter().zip(d_chunks.iter_mut()) {
                let mut tmp = [0.0f32; 8];
                let mut sg = [0u32; 8];

                for k in 0..8 {
                    let raw = i16::from_le_bytes([b16[k * 2], b16[k * 2 + 1]]);
                    let sc = raw as f32 * scale;
                    tile_clipped += u32::from(sc.abs() > 1.0);
                    let v = clamp_unit(sc);
                    tmp[k] = v;
                    sg[k] = sign_bit_nonneg_scale(v);
                }

                *d8 = tmp;

                p0 = fast_max(p0, fast_max(tmp[0].abs(), tmp[4].abs()));
                p1 = fast_max(p1, fast_max(tmp[1].abs(), tmp[5].abs()));
                p2 = fast_max(p2, fast_max(tmp[2].abs(), tmp[6].abs()));
                p3 = fast_max(p3, fast_max(tmp[3].abs(), tmp[7].abs()));

                s0 += tmp[0] * tmp[0] + tmp[4] * tmp[4];
                s1 += tmp[1] * tmp[1] + tmp[5] * tmp[5];
                s2 += tmp[2] * tmp[2] + tmp[6] * tmp[6];
                s3 += tmp[3] * tmp[3] + tmp[7] * tmp[7];

                tile_crossings += (sg[0] ^ prev_sign)
                    + (sg[1] ^ sg[0])
                    + (sg[2] ^ sg[1])
                    + (sg[3] ^ sg[2])
                    + (sg[4] ^ sg[3])
                    + (sg[5] ^ sg[4])
                    + (sg[6] ^ sg[5])
                    + (sg[7] ^ sg[6]);
                prev_sign = sg[7];
            }

            sum_sq += ((s0 + s1) + (s2 + s3)) as f64;
            peak = fast_max(peak, fast_max(fast_max(p0, p1), fast_max(p2, p3)));
            clipped += tile_clipped;
            crossings += tile_crossings;
        }
    } else {
        for (tb, td) in tile_bytes.iter().zip(tile_dst.iter_mut()) {
            let (b_chunks, _) = tb.as_chunks::<2>();
            let mut tile_sum = 0.0f32;
            let mut tile_peak = 0.0f32;
            for (b2, slot) in b_chunks.iter().zip(td.iter_mut()) {
                let raw = i16::from_le_bytes(*b2);
                let sc = raw as f32 * scale;
                clipped += u32::from(sc.abs() > 1.0);
                let v = clamp_unit(sc);
                *slot = v;
                tile_peak = fast_max(tile_peak, v.abs());
                tile_sum += v * v;
                let g = sign_bit_general(v);
                crossings += g ^ prev_sign;
                prev_sign = g;
            }
            sum_sq += tile_sum as f64;
            peak = fast_max(peak, tile_peak);
        }
    }

    let (rem_pairs, _) = rem_bytes.as_chunks::<2>();
    let processed = sample_count - rem_dst.len();
    for (idx, (b2, slot)) in rem_pairs.iter().zip(rem_dst.iter_mut()).enumerate() {
        let raw = i16::from_le_bytes(*b2);
        let sc = raw as f32 * scale;
        clipped += u32::from(sc.abs() > 1.0);
        let v = clamp_unit(sc);
        *slot = v;
        peak = fast_max(peak, v.abs());
        let vd = v as f64;
        sum_sq += vd * vd;
        let g = if nonneg_scale {
            sign_bit_nonneg_scale(v)
        } else {
            sign_bit_general(v)
        };
        if processed + idx > 0 {
            crossings += g ^ prev_sign;
        }
        prev_sign = g;
    }

    let rms = (sum_sq / sample_count as f64).sqrt() as f32;
    let rms_dbfs = if rms > 1e-6 {
        fast_max(20.0 * (rms as f64).log10() as f32, MIN_DBFS)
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
            clamp_unit(s * safe_gain)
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
    clamp_unit(((a * t + b) * t + c) * t + p1)
}

#[inline(always)]
fn catmull_rom_weights(t: f32) -> [f32; 4] {
    let t2 = t * t;
    let t3 = t2 * t;
    [
        -0.5 * t3 + t2 - 0.5 * t,
        1.5 * t3 - 2.5 * t2 + 1.0,
        -1.5 * t3 + 2.0 * t2 + 0.5 * t,
        0.5 * t3 - 0.5 * t2,
    ]
}

/// 4-tap Catmull-Rom cubic resampler for mono float32 audio.
/// Uses exact rational polyphase phase-stepping with an L1-resident Catmull-Rom weight LUT
/// for common audio sample-rate ratios (eliminating float-to-int casts and per-sample polynomials).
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

    let in_len = input.len();
    let last_idx = (in_len - 1) as isize;
    let dst = &mut output[..out_len];

    // Fast path for exact integer decimation (e.g. 48kHz->16kHz = 3x, 32kHz->16kHz = 2x):
    // when step is an exact integer, t == 0.0 at every sample, so Catmull-Rom evaluates exactly to p1.
    if src_rate.is_multiple_of(dst_rate) {
        let stride = (src_rate / dst_rate) as usize;
        for (i, slot) in dst.iter_mut().enumerate() {
            let idx = (i * stride).min(in_len - 1);
            *slot = clamp_unit(input[idx]);
        }
        return Ok(out_len);
    }

    let g = gcd_u32(src_rate, dst_rate);
    let p = (src_rate / g) as usize;
    let q = (dst_rate / g) as usize;
    let step_whole = p / q;
    let step_rem = p % q;
    let inv_q = 1.0f64 / (q as f64);

    // Exact integer interior range where base >= 1 and base + 2 < in_len (i.e., base <= in_len - 3).
    let interior_start = if in_len >= 4 {
        q.div_ceil(p).min(out_len)
    } else {
        out_len
    };
    let interior_end = if in_len >= 4 {
        let max_num = ((in_len - 2) as u128) * (q as u128) - 1;
        ((max_num / (p as u128)) as usize + 1).min(out_len)
    } else {
        0
    };

    // Leading boundary samples
    for (i, slot) in dst[..interior_start].iter_mut().enumerate() {
        let num = (i as u128) * (p as u128);
        let base = (num / (q as u128)) as isize;
        let rem = (num % (q as u128)) as usize;
        let t = (rem as f64 * inv_q) as f32;
        let p0 = input[(base - 1).clamp(0, last_idx) as usize];
        let p1 = input[base.clamp(0, last_idx) as usize];
        let p2 = input[(base + 1).clamp(0, last_idx) as usize];
        let p3 = input[(base + 2).clamp(0, last_idx) as usize];
        *slot = catmull_rom(p0, p1, p2, p3, t);
    }

    // Interior hot loop: exact integer phase accumulator + branchless carry + polyphase LUT
    if interior_start < interior_end {
        let num0 = (interior_start as u128) * (p as u128);
        let mut off = (num0 / (q as u128)) as usize - 1; // off = base - 1, guaranteed >= 0 and off + 3 < in_len
        let mut rem = (num0 % (q as u128)) as usize;

        if q <= POLYPHASE_LUT_MAX_Q {
            let mut lut = [[0.0f32; 4]; POLYPHASE_LUT_MAX_Q];
            for (r, entry) in lut.iter_mut().take(q).enumerate() {
                *entry = catmull_rom_weights((r as f64 * inv_q) as f32);
            }
            let lut_q = &lut[..q];

            for slot in &mut dst[interior_start..interior_end] {
                let w = lut_q[rem];
                let x = &input[off..off + 4];
                let v = (w[0] * x[0] + w[1] * x[1]) + (w[2] * x[2] + w[3] * x[3]);
                *slot = clamp_unit(v);

                let next_rem = rem + step_rem;
                let wrap = usize::from(next_rem >= q);
                rem = next_rem - wrap * q;
                off += step_whole + wrap;
            }
        } else {
            let inv_q_f32 = inv_q as f32;
            for slot in &mut dst[interior_start..interior_end] {
                let t = rem as f32 * inv_q_f32;
                let x = &input[off..off + 4];
                *slot = catmull_rom(x[0], x[1], x[2], x[3], t);

                let next_rem = rem + step_rem;
                let wrap = usize::from(next_rem >= q);
                rem = next_rem - wrap * q;
                off += step_whole + wrap;
            }
        }
    }

    // Trailing boundary samples
    let tail_start = interior_start.max(interior_end);
    for (offset, slot) in dst[tail_start..].iter_mut().enumerate() {
        let i = tail_start + offset;
        let num = (i as u128) * (p as u128);
        let base = (num / (q as u128)) as isize;
        let rem = (num % (q as u128)) as usize;
        let t = (rem as f64 * inv_q) as f32;
        let p0 = input[(base - 1).clamp(0, last_idx) as usize];
        let p1 = input[base.clamp(0, last_idx) as usize];
        let p2 = input[(base + 1).clamp(0, last_idx) as usize];
        let p3 = input[(base + 2).clamp(0, last_idx) as usize];
        *slot = catmull_rom(p0, p1, p2, p3, t);
    }

    Ok(out_len)
}
