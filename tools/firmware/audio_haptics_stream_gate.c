/* Experimental USB0 audio / configured I2S-DMA decode window. Requires the companion stock
 * ISR acknowledgement patch; setting usb_window alone is not supported. */
#include "audio_haptics_stream.h"
static audio_stream_queue *const queue = (audio_stream_queue *)0x20021400;
static volatile uint32_t *const enable = (volatile uint32_t *)0xE000E100;
static volatile uint32_t *const disable = (volatile uint32_t *)0xE000E180;
static volatile uint32_t *const usb_enable = (volatile uint32_t *)0x40084024;

void audio_haptics_stream_enter_gate(audio_stream_gate *gate)
{
    __asm__ volatile ("mrs %0, primask\n cpsid i" : "=r"(gate->mask) :: "memory");
    gate->window = 0;
    if (!queue->usb_window || gate->mask) return;
    gate->enable0 = enable[0]; gate->enable1 = enable[1]; gate->usb_mask = *usb_enable;
    const uint32_t audio_irqs = (1u << 28) | (1u << 1);
    if ((gate->enable0 & audio_irqs) != audio_irqs || !(gate->usb_mask & (1u << 6))) {
        ++queue->window_errors; return;
    }
    *usb_enable = gate->usb_mask & (1u << 6);
    disable[0] = gate->enable0 & ~audio_irqs; disable[1] = gate->enable1;
    gate->window = 1; ++queue->window_count;
    __asm__ volatile ("dsb\n isb\n cpsie i" ::: "memory");
}

void audio_haptics_stream_leave_gate(const audio_stream_gate *gate)
{
    __asm__ volatile ("cpsid i" ::: "memory");
    if (gate->window) {
        *usb_enable = gate->usb_mask;
        enable[0] = gate->enable0; enable[1] = gate->enable1;
    }
    __asm__ volatile ("dmb\n msr primask, %0" :: "r"(gate->mask) : "memory");
}
