/* Experimental replay-only SPSC input queue; no real-device allocation. */
#ifndef AUDIO_HAPTICS_STREAM_H
#define AUDIO_HAPTICS_STREAM_H
#include "audio_haptics_core.h"

enum { STREAM_CAPACITY = 32, STREAM_BATCH = 8 };
typedef struct {
    volatile uint32_t head, tail, attempts, accepted, processed, overflow;
    volatile uint32_t flushed, disabled, invalid, stale, fault;
    volatile uint32_t accepted_pcm, processed_pcm, flushed_pcm, peak, last_tick;
    volatile uint32_t live_levels, snapshot_tick, snapshot_source, generation;
    volatile uint32_t snapshot_generation, usb_window, window_errors, window_count;
} audio_stream_queue;
typedef struct { uint32_t source, tick; int16_t pcm[96]; } audio_stream_entry;
_Static_assert(sizeof(audio_stream_queue) == 96, "Stream metadata ABI");
_Static_assert(sizeof(audio_stream_entry) == 200, "Stream entry ABI");

void audio_haptics_stream_enqueue(const int16_t *, uint32_t);
void audio_haptics_stream_enqueue_only(const int16_t *, uint32_t);
void audio_haptics_stream_flush(void);
void audio_haptics_stream_worker(void);
void audio_haptics_stream_snapshot(void);
typedef struct { uint32_t mask, enable0, enable1, usb_mask, window; } audio_stream_gate;
void audio_haptics_stream_enter_gate(audio_stream_gate *);
void audio_haptics_stream_leave_gate(const audio_stream_gate *);
#endif
