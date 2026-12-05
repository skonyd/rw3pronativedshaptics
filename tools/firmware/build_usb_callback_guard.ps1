param([string]$Zig = 'zig', [string]$Output = 'TestResults/firmware-lab/usb-callback-guard')
$ErrorActionPreference = 'Stop'
$out = (New-Item -ItemType Directory -Force -Path $Output).FullName
$env:ZIG_LOCAL_CACHE_DIR = Join-Path $out 'zig-cache'
$env:ZIG_GLOBAL_CACHE_DIR = Join-Path $out 'zig-global-cache'
$elf = Join-Path $out 'usb_callback_guard.elf'
$bin = Join-Path $out 'usb_callback_guard.bin'
& $Zig cc -target thumb-freestanding-eabi -mcpu=cortex_m4 -Oz -g -nostdlib '-Wl,-e,usb_callback_guard' `
    -T (Join-Path $PSScriptRoot 'usb_callback_guard.ld') (Join-Path $PSScriptRoot 'usb_callback_guard.S') -o $elf
if ($LASTEXITCODE -ne 0) { throw 'Callback guard build failed.' }
& $Zig objcopy -O binary --only-section=.text $elf $bin
if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $bin).Length -gt 256) { throw 'Guard extraction/size failed.' }
Get-FileHash -LiteralPath $bin, $elf
