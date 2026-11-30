param([string]$Zig = 'zig', [string]$Output = 'TestResults/firmware-lab/audio-lease')
$ErrorActionPreference = 'Stop'
$out = (New-Item -ItemType Directory -Force -Path $Output).FullName
$env:ZIG_LOCAL_CACHE_DIR = Join-Path $out 'zig-cache'
$env:ZIG_GLOBAL_CACHE_DIR = Join-Path $out 'zig-global-cache'
$flags = @('-target', 'thumb-freestanding-eabi', '-mcpu=cortex_m4', '-Oz', '-g',
    '-Wall', '-Wextra', '-Werror', '-ffreestanding', '-fno-builtin', '-fno-unwind-tables', '-ffunction-sections')
$objects = @()
foreach ($source in @('audio_haptics_lease.c', 'audio_haptics_lease.S')) {
    $object = Join-Path $out ($source + '.o')
    & $Zig cc @flags -c (Join-Path $PSScriptRoot $source) -o $object
    if ($LASTEXITCODE -ne 0) { throw "Lease compilation failed: $source" }
    $objects += $object
}
$elf = Join-Path $out 'audio_haptics_lease.elf'
$bin = Join-Path $out 'audio_haptics_lease.bin'
& $Zig cc @flags -nostdlib '-Wl,--gc-sections' '-Wl,-e,lease_foreground' -T (Join-Path $PSScriptRoot 'audio_haptics_lease.ld') @objects -o $elf
if ($LASTEXITCODE -ne 0) { throw 'Lease link failed.' }
& $Zig objcopy -O binary --only-section=.text $elf $bin
if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $bin).Length -gt 4096) { throw 'Lease binary extraction/size failed.' }
Get-FileHash -LiteralPath $bin, $elf
