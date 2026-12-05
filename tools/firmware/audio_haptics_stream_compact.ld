/* Compact replay module. The base is still outside the installed Dev2 image. */
ENTRY(audio_haptics_step)
SECTIONS
{
    .text 0x00100000 :
    {
        KEEP(*(.text.audio_haptics_step))
        KEEP(*(.text.audio_haptics_tap))
        KEEP(*(.text.audio_haptics_replay_worker))
        KEEP(*(.text.audio_haptics_foreground))
        KEEP(*(.text.audio_haptics_boot))
        KEEP(*(.text.audio_haptics_publish_foreground))
        KEEP(*(.text.audio_haptics_encode_frame))
        KEEP(*(.text.audio_haptics_game_notice))
        KEEP(*(.text.audio_haptics_stream_worker))
        *(.text .text.*)
    }
}
