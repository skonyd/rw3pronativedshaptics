#include "audio_haptics_stream.h"

static audio_stream_queue *const queue = (audio_stream_queue *)0x20021400;
static audio_stream_entry *const entries = (audio_stream_entry *)0x20022000;
static volatile uint32_t *const mailbox = (volatile uint32_t *)0x200240C0;
static volatile uint32_t *const tick = (volatile uint32_t *)0x200139F4;
static audio_haptics_state *const state = (audio_haptics_state *)0x20021000;
static uint8_t *const levels = (uint8_t *)&((audio_stream_queue *)0x20021400)->live_levels;
static void process(unsigned limit);

static uint32_t mask(void)
{
    uint32_t saved;
    __asm__ volatile ("mrs %0, primask\n cpsid i" : "=r"(saved) :: "memory");
    return saved;
}
static void restore(uint32_t saved)
{
    __asm__ volatile ("dmb\n msr primask, %0" :: "r"(saved) : "memory");
}
static void reset(void) { audio_haptics_step(state, (const int16_t *)0x20024000, 0, levels); }

void audio_haptics_stream_enqueue_only(const int16_t *pcm, uint32_t bytes)
{
    ++queue->attempts;
    if (!mailbox[0]) { ++queue->disabled; return; }
    uint32_t source = (uint32_t)pcm;
    uint32_t alternate = source >= 0x200057AC && source <= 0x20006EEC &&
                         (source - 0x200057AC) % 192 == 0;
    uint32_t main = source >= 0x20013A38 && source <= 0x20013BB8 &&
                    (source - 0x20013A38) % 192 == 0;
    if (bytes != 192 || (source != 0x200056EC && !alternate && !main)) {
        ++queue->invalid; queue->fault = 1; return;
    }
    uint32_t head = queue->head, used = head - queue->tail;
    if (used >= STREAM_CAPACITY) { ++queue->overflow; queue->fault = 1; return; }
    audio_stream_entry *entry = &entries[head & (STREAM_CAPACITY - 1)];
    entry->source = source; entry->tick = *tick;
    /* Valid sources and entry payloads are four-byte aligned. Keep the copy
     * defined as bytes while allowing a word/block-copy implementation. */
    __builtin_memcpy(entry->pcm, __builtin_assume_aligned(pcm, 4), 192);
    __asm__ volatile ("dmb" ::: "memory");
    queue->head = head + 1;
    ++queue->accepted;
    if (source != 0x200056EC) ++queue->accepted_pcm;
    if (used + 1 > queue->peak) queue->peak = used + 1;
    mailbox[1] = 1;
}

/* Production tap: at most one DSP block per DMA callback. The foreground
 * never mutates the filter concurrently; it only snapshots completed levels. */
void audio_haptics_stream_enqueue(const int16_t *pcm, uint32_t bytes)
{
    audio_haptics_stream_enqueue_only(pcm, bytes);
    process(1);
    mailbox[1] = 1;
}

/* Only the foreground owns tail. The short critical section includes no DSP
 * or payload copy. New producer work after the snapshot remains queued. */
void audio_haptics_stream_flush(void)
{
    uint32_t saved = mask();
    uint32_t tail = queue->tail, head = queue->head;
    uint32_t count = head - tail;
    if (count > STREAM_CAPACITY) {
        ++queue->invalid;
    } else {
        for (uint32_t n = 0; n < count; ++n)
            if (entries[(tail + n) & (STREAM_CAPACITY - 1)].source != 0x200056EC) ++queue->flushed_pcm;
        queue->flushed += count;
    }
    queue->tail = head; queue->fault = 0; ++queue->generation;
    mailbox[1] = 0; mailbox[2] = 0x200056EC;
    reset();
    restore(saved);
}

static void process(unsigned limit)
{
    if (!mailbox[0] || queue->fault || queue->head - queue->tail > STREAM_CAPACITY) {
        audio_haptics_stream_flush(); return;
    }
    for (unsigned batch = 0; batch < limit; ++batch) {
        uint32_t tail = queue->tail;
        if (tail == queue->head) break;
        __asm__ volatile ("dmb" ::: "memory");
        audio_stream_entry *entry = &entries[tail & (STREAM_CAPACITY - 1)];
        if ((uint32_t)(*tick - entry->tick) >= 250) {
            ++queue->stale; ++queue->flushed;
            if (entry->source != 0x200056EC) ++queue->flushed_pcm;
            reset();
        } else {
            audio_haptics_step(state, entry->pcm, entry->source != 0x200056EC, levels);
            ++queue->processed;
            if (entry->source != 0x200056EC) ++queue->processed_pcm;
            queue->last_tick = entry->tick;
            mailbox[2] = entry->source;
        }
        __asm__ volatile ("dmb" ::: "memory");
        queue->tail = tail + 1;
        if (queue->fault || !mailbox[0]) { audio_haptics_stream_flush(); return; }
    }
    /* Prevent a producer setting READY between our empty test and clear. */
    uint32_t saved = mask();
    mailbox[1] = queue->head != queue->tail;
    restore(saved);
}

/* Explicit backlog/fault test entry; not invoked by the live foreground. */
void audio_haptics_stream_worker(void) { process(STREAM_BATCH); }

void audio_haptics_stream_snapshot(void)
{
    uint32_t saved = mask();
    if (!mailbox[0] || queue->fault) audio_haptics_stream_flush();
    uint32_t *const published = (uint32_t *)0x20021100;
    *published = queue->live_levels;
    queue->snapshot_tick = queue->last_tick;
    queue->snapshot_source = mailbox[2];
    queue->snapshot_generation = queue->generation;
    mailbox[1] = 0;
    restore(saved);
}
