param(
    [string]$Zig = 'zig',
    [string]$Output = 'TestResults/firmware-lab/audio-stream',
    [switch]$Compact
)
$ErrorActionPreference = 'Stop'
$out = (New-Item -ItemType Directory -Force -Path $Output).FullName
$env:ZIG_LOCAL_CACHE_DIR = Join-Path $out 'zig-cache'
$env:ZIG_GLOBAL_CACHE_DIR = Join-Path $out 'zig-global-cache'
$flags = @('-target', 'thumb-freestanding-eabi', '-mcpu=cortex_m4', '-Oz', '-g',
    '-Wall', '-Wextra', '-Werror', '-ffreestanding', '-fno-builtin',
    '-fno-unwind-tables', '-ffunction-sections')
$objects = @()
foreach ($source in @('audio_haptics_core.c', 'audio_haptics_stream.c', 'audio_haptics_stream_gate.c',
                     'audio_haptics_stream_publish.c', 'audio_haptics_stream_tap.S')) {
    $object = Join-Path $out ($source + '.o')
    $extra = @()
    if ($source -eq 'audio_haptics_core.c') { $extra = @('-Daudio_haptics_replay_worker=audio_haptics_legacy_worker') }
    & $Zig cc @flags @extra -c (Join-Path $PSScriptRoot $source) -o $object
    if ($LASTEXITCODE -ne 0) { throw "Stream module compilation failed: $source" }
    $objects += $object
}
$stem = 'audio_haptics_stream'
$layout = 'audio_haptics_stream_sim.ld'
if ($Compact) {
    $stem = 'audio_haptics_stream_compact'
    $layout = 'audio_haptics_stream_compact.ld'
}
$elf = Join-Path $out "$stem.elf"
$bin = Join-Path $out "$stem.bin"
& $Zig cc @flags -nostdlib '-Wl,--gc-sections' '-Wl,-e,audio_haptics_step' `
    -T (Join-Path $PSScriptRoot $layout) @objects -o $elf
if ($LASTEXITCODE -ne 0) { throw 'Stream module link failed.' }
& $Zig objcopy -O binary --only-section=.text $elf $bin
if ($LASTEXITCODE -ne 0) { throw 'Stream module text extraction failed.' }
if ((Get-Item -LiteralPath $bin).Length -gt 8192) { throw 'Stream module exceeds simulator-only 8 KiB allocation.' }
Get-FileHash -LiteralPath $bin, $elf
