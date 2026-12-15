use std::panic::{catch_unwind, AssertUnwindSafe};
use std::slice;

use crate::dsp::{self, VdcMeterResult};
use crate::transcript;
use crate::vad::{self, VdcVadConfig, VdcVadSummary};

#[repr(C)]
pub struct VdcBuf {
    pub ptr: *mut u8,
    pub len: usize,
}

impl VdcBuf {
    fn empty() -> Self {
        Self {
            ptr: std::ptr::null_mut(),
            len: 0,
        }
    }

    fn from_string(s: String) -> Self {
        if s.is_empty() {
            return Self::empty();
        }
        let mut boxed = s.into_bytes().into_boxed_slice();
        let len = boxed.len();
        let ptr = boxed.as_mut_ptr();
        std::mem::forget(boxed);
        Self { ptr, len }
    }
}

unsafe fn bytes_to_str<'a>(ptr: *const u8, len: usize) -> Option<&'a str> {
    if len == 0 {
        return Some("");
    }
    if ptr.is_null() {
        return None;
    }
    let bytes = unsafe { slice::from_raw_parts(ptr, len) };
    std::str::from_utf8(bytes).ok()
}

#[no_mangle]
pub extern "C" fn vdc_abi_version() -> u32 {
    1
}

#[no_mangle]
pub extern "C" fn vdc_free_buf(buf: VdcBuf) {
    if buf.ptr.is_null() || buf.len == 0 {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| unsafe {
        let slice_ptr = std::ptr::slice_from_raw_parts_mut(buf.ptr, buf.len);
        drop(Box::from_raw(slice_ptr));
    }));
}

#[no_mangle]
pub extern "C" fn vdc_resampled_len(input_len: usize, src_rate: u32, dst_rate: u32) -> usize {
    dsp::resampled_len(input_len, src_rate, dst_rate)
}

#[no_mangle]
/// # Safety
/// Caller must pass valid buffer pointers matching the provided capacities.
pub unsafe extern "C" fn vdc_pcm16_to_f32_meter(
    pcm16_bytes: *const u8,
    byte_len: usize,
    gain: f32,
    out_f32: *mut f32,
    out_capacity: usize,
    out_meter: *mut VdcMeterResult,
) -> i64 {
    catch_unwind(AssertUnwindSafe(|| {
        let sample_count = byte_len / 2;
        let input = if byte_len == 0 {
            &[]
        } else if pcm16_bytes.is_null() {
            return -1;
        } else {
            unsafe { slice::from_raw_parts(pcm16_bytes, byte_len) }
        };
        let output = if sample_count == 0 {
            &mut []
        } else if out_f32.is_null() || out_capacity < sample_count {
            return -1;
        } else {
            unsafe { slice::from_raw_parts_mut(out_f32, out_capacity) }
        };

        match dsp::pcm16_to_f32_and_meter(input, gain, output) {
            Ok((written, meter)) => {
                if !out_meter.is_null() {
                    unsafe { *out_meter = meter };
                }
                written as i64
            }
            Err(_) => -1,
        }
    }))
    .unwrap_or(-1)
}

#[no_mangle]
/// # Safety
/// Caller must pass valid buffer pointers matching the provided capacities.
pub unsafe extern "C" fn vdc_f32_to_pcm16(
    samples: *const f32,
    sample_len: usize,
    gain: f32,
    out_pcm16_bytes: *mut u8,
    out_byte_capacity: usize,
) -> i64 {
    catch_unwind(AssertUnwindSafe(|| {
        let input = if sample_len == 0 {
            &[]
        } else if samples.is_null() {
            return -1;
        } else {
            unsafe { slice::from_raw_parts(samples, sample_len) }
        };
        let output = if sample_len == 0 {
            &mut []
        } else if out_pcm16_bytes.is_null() || out_byte_capacity < sample_len * 2 {
            return -1;
        } else {
            unsafe { slice::from_raw_parts_mut(out_pcm16_bytes, out_byte_capacity) }
        };

        match dsp::f32_to_pcm16(input, gain, output) {
            Ok(written) => written as i64,
            Err(_) => -1,
        }
    }))
    .unwrap_or(-1)
}

#[no_mangle]
/// # Safety
/// Caller must pass valid buffer pointers matching the provided capacities.
pub unsafe extern "C" fn vdc_resample_f32(
    input: *const f32,
    input_len: usize,
    src_rate: u32,
    dst_rate: u32,
    output: *mut f32,
    out_capacity: usize,
) -> i64 {
    catch_unwind(AssertUnwindSafe(|| {
        let inp = if input_len == 0 {
            &[]
        } else if input.is_null() {
            return -1;
        } else {
            unsafe { slice::from_raw_parts(input, input_len) }
        };
        let needed = dsp::resampled_len(input_len, src_rate, dst_rate);
        let out = if needed == 0 {
            &mut []
        } else if output.is_null() || out_capacity < needed {
            return -1;
        } else {
            unsafe { slice::from_raw_parts_mut(output, out_capacity) }
        };

        match dsp::resample_f32(inp, src_rate, dst_rate, out) {
            Ok(written) => written as i64,
            Err(_) => -1,
        }
    }))
    .unwrap_or(-1)
}

#[no_mangle]
/// # Safety
/// Caller must pass valid buffer pointers matching the provided capacities.
pub unsafe extern "C" fn vdc_vad_analyze_f32(
    samples: *const f32,
    sample_len: usize,
    config: VdcVadConfig,
    out_frame_flags: *mut u8,
    out_flags_capacity: usize,
    out_summary: *mut VdcVadSummary,
) -> i64 {
    catch_unwind(AssertUnwindSafe(|| {
        let inp = if sample_len == 0 {
            &[]
        } else if samples.is_null() {
            return -1;
        } else {
            unsafe { slice::from_raw_parts(samples, sample_len) }
        };
        let flags_opt = if out_frame_flags.is_null() || out_flags_capacity == 0 {
            None
        } else {
            Some(unsafe { slice::from_raw_parts_mut(out_frame_flags, out_flags_capacity) })
        };

        match vad::analyze_vad_f32(inp, config, flags_opt) {
            Ok(summary) => {
                if !out_summary.is_null() {
                    unsafe { *out_summary = summary };
                }
                summary.total_frames as i64
            }
            Err(_) => -1,
        }
    }))
    .unwrap_or(-1)
}

#[no_mangle]
/// # Safety
/// Caller must pass a valid UTF-8 byte pointer matching text_len.
pub unsafe extern "C" fn vdc_normalize_transcript(
    text_ptr: *const u8,
    text_len: usize,
) -> VdcBuf {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(text) = (unsafe { bytes_to_str(text_ptr, text_len) }) else {
            return VdcBuf::empty();
        };
        VdcBuf::from_string(transcript::normalize_transcript(text))
    }))
    .unwrap_or_else(|_| VdcBuf::empty())
}

#[no_mangle]
/// # Safety
/// Caller must pass a valid UTF-8 byte pointer matching batch_len.
pub unsafe extern "C" fn vdc_normalize_transcript_batch(
    batch_ptr: *const u8,
    batch_len: usize,
) -> VdcBuf {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(batch) = (unsafe { bytes_to_str(batch_ptr, batch_len) }) else {
            return VdcBuf::empty();
        };
        VdcBuf::from_string(transcript::normalize_transcript_batch(batch))
    }))
    .unwrap_or_else(|_| VdcBuf::empty())
}
