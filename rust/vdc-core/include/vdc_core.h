#ifndef VDC_CORE_H
#define VDC_CORE_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct VdcBuf {
    uint8_t *ptr;
    size_t len;
} VdcBuf;

typedef struct VdcMeterResult {
    float rms;
    float peak;
    float rms_dbfs;
    float zcr;
    uint32_t clipped_samples;
} VdcMeterResult;

typedef struct VdcVadConfig {
    float energy_threshold;
    float zcr_min;
    float zcr_max;
    uint32_t frame_samples;
    uint32_t hangover_frames;
} VdcVadConfig;

typedef struct VdcVadSummary {
    uint32_t total_frames;
    uint32_t speech_frames;
    float speech_ratio;
    float max_frame_rms;
} VdcVadSummary;

/* Returns C-ABI version (currently 1). */
uint32_t vdc_abi_version(void);

/* Releases a VdcBuf returned by vdc_normalize_transcript*. Safe on NULL. */
void vdc_free_buf(VdcBuf buf);

/* Converts little-endian PCM16 bytes to normalized float32 [-1, 1] with gain/clamping
 * and computes RMS, peak, dBFS, ZCR, and clipped sample count in one pass.
 * Returns sample count written, or -1 on error. */
int64_t vdc_pcm16_to_f32_meter(
    const uint8_t *pcm16_bytes, size_t byte_len,
    float gain,
    float *out_f32, size_t out_capacity,
    VdcMeterResult *out_meter);

/* Converts float32 [-1, 1] samples to little-endian PCM16 bytes with gain/clamping.
 * Returns bytes written (2 * sample_len), or -1 on error. */
int64_t vdc_f32_to_pcm16(
    const float *samples, size_t sample_len,
    float gain,
    uint8_t *out_pcm16_bytes, size_t out_byte_capacity);

/* Computes required output sample count for resampling input_len samples from src_rate to dst_rate. */
size_t vdc_resampled_len(size_t input_len, uint32_t src_rate, uint32_t dst_rate);

/* 4-tap Catmull-Rom cubic resampler for mono float32 audio.
 * Returns output samples written, or -1 on error. */
int64_t vdc_resample_f32(
    const float *input, size_t input_len,
    uint32_t src_rate, uint32_t dst_rate,
    float *output, size_t out_capacity);

/* Energy + Zero-Crossing-Rate VAD with hangover smoothing.
 * Writes 1 (speech) or 0 (silence) per frame into out_frame_flags (if non-NULL).
 * Returns total_frames analyzed, or -1 on error. */
int64_t vdc_vad_analyze_f32(
    const float *samples, size_t sample_len,
    VdcVadConfig config,
    uint8_t *out_frame_flags, size_t out_flags_capacity,
    VdcVadSummary *out_summary);

/* Normalizes a Whisper transcript chunk: strips noise/timestamp tags, executes spoken
 * voice commands (punctuation, new line/paragraph, scratch that), fixes spacing & casing. */
VdcBuf vdc_normalize_transcript(const uint8_t *text_ptr, size_t text_len);

/* Batch-normalizes '\0'-separated UTF-8 transcript strings in a single FFI call. */
VdcBuf vdc_normalize_transcript_batch(const uint8_t *batch_ptr, size_t batch_len);

#ifdef __cplusplus
}
#endif

#endif /* VDC_CORE_H */
