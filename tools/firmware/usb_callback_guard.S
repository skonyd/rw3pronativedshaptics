/* Simulator-only wrapper for the stock Xbox EP1 application callback.
 * The SDK cancel sentinel is a full 32-bit length, not a byte count.
 * Preserve zero-length/valid <=64 input and other event behavior unchanged. */
.syntax unified
.thumb
.section .text.usb_callback_guard, "ax", %progbits
.thumb_func
.global usb_callback_guard
usb_callback_guard:
    push {r3, r4}
    mrs r4, APSR
    cmp r1, #2
    bne forward
    cmp r2, #0
    beq reject
    ldr r3, [r2, #4]
    cmp r3, #64
    bhi reject
forward:
    msr APSR_nzcvq, r4
    pop {r3, r4}
    ldr.w pc, original
reject:
    msr APSR_nzcvq, r4
    pop {r3, r4}
    mov.w r0, #0
    bx lr
    .align 2
original:
    .word 0x00025E95
