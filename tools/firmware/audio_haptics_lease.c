/* Offline foreground-stall supervisor. Simulator addresses only.
 * Requires an otherwise unused MRT channel 1 and the explicit IRQ wrapper.
 * It cannot run while PRIMASK/BASEPRI/NVIC masks its interrupt. */
#include <stdint.h>
typedef struct {
    volatile uint32_t enabled, armed, observed_publications, renewals;
    volatile uint32_t stops, busy_deferrals, game_deferrals, failures;
} lease_state;
_Static_assert(sizeof(lease_state) == 32, "Lease state ABI");
typedef struct { volatile uint32_t interval, timer, control, status; } channel;
static lease_state *const lease = (lease_state *)0x20024600;
static channel *const deadline = (channel *)0x4000D010;
static volatile uint32_t *const pub = (volatile uint32_t *)0x20024200;
static volatile uint32_t *const input_enabled = (volatile uint32_t *)0x200240C0;
static volatile uint8_t *const pending = (volatile uint8_t *)0x20000B2C;
/* 40 ms is a test policy for the candidate's 12-counter-tick publication.
 * It is not a validated physical/default production timeout. */
enum { LOAD = 0x80000000u, PERIOD = 3840000u, RETRY = 96000u };

static uint32_t lock(void) {
    uint32_t saved;
    __asm__ volatile ("mrs %0, primask\n cpsid i" : "=r"(saved) :: "memory");
    return saved;
}
static void unlock(uint32_t saved) {
    __asm__ volatile ("dmb\n msr primask, %0" :: "r"(saved) : "memory");
}
static void disarm(void) {
    deadline->control = 0;
    deadline->interval = LOAD;
    deadline->status = 1;
    lease->armed = 0;
}

void audio_haptics_lease_observe(void) {
    uint32_t saved = lock();
    if (!lease->enabled || !pub[1] || pub[2] || *pending) {
        disarm();
    } else if (pub[5] != lease->observed_publications) {
        deadline->status = 1;
        deadline->control = 3; /* interrupt + one-shot */
        deadline->interval = LOAD | PERIOD;
        lease->armed = 1;
        ++lease->renewals;
    }
    lease->observed_publications = pub[5];
    unlock(saved);
}

void audio_haptics_lease_interrupt(void) {
    uint32_t saved = lock();
    if (!(deadline->status & 1)) { unlock(saved); return; }
    deadline->status = 1;
    if (!lease->enabled || !lease->armed) {
        disarm();
    } else if (!pub[1] || pub[2] || *pending) {
        ++lease->game_deferrals;
        disarm();
    } else if (*(volatile uint8_t *)0x20000EC4 || *(volatile uint8_t *)0x20000EC8) {
        /* Never recurse into an occupied stock decoder. Stop is deferred,
         * explicitly counted, and retried after one supplied millisecond. */
        ++lease->busy_deferrals;
        deadline->interval = LOAD | RETRY;
    } else {
        uint32_t enabled = *input_enabled;
        *input_enabled = 0;
        ((void (*)(void))0x00100C01)();
        *input_enabled = enabled;
        if (!pub[1]) ++lease->stops;
        else ++lease->failures;
        disarm();
    }
    unlock(saved);
}
