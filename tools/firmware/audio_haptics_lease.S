.syntax unified
.thumb
.section .text.lease_foreground, "ax", %progbits
.thumb_func
.global lease_foreground
lease_foreground:
    push {r0-r3, r4, lr}
    mrs r4, APSR
    ldr r0, =0x00100A01
    blx r0
    bl audio_haptics_lease_observe
    msr APSR_nzcvq, r4
    pop {r0-r3, r4, pc}
    .ltorg

.section .text.lease_mrt_irq, "ax", %progbits
.thumb_func
.global lease_mrt_irq
lease_mrt_irq:
    push {r0-r3, r12, lr}
    bl audio_haptics_lease_interrupt
    pop.w {r0-r3, r12, lr}
    ldr.w pc, original
    .align 2
original:
    .word 0x0001485D
