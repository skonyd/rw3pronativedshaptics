ENTRY(usb_callback_guard)
SECTIONS { .text 0x00120000 : { KEEP(*(.text.usb_callback_guard)) } }
