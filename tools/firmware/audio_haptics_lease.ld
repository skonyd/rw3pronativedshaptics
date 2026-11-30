ENTRY(lease_foreground)
SECTIONS {
    .text 0x00110000 : {
        KEEP(*(.text.lease_foreground))
        . = 0x00110080;
        KEEP(*(.text.lease_mrt_irq))
        *(.text .text.*)
    }
}
