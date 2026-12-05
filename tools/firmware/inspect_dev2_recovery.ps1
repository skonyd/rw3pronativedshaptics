param([Parameter(Mandatory)][string]$StockUpdater)

$ErrorActionPreference = 'Stop'
$updater = (Resolve-Path -LiteralPath $StockUpdater).Path
$signature = Get-AuthenticodeSignature -LiteralPath $updater
$digest = Get-FileHash -LiteralPath $updater -Algorithm SHA256
$signer = $signature.SignerCertificate.Subject

$devices = & pnputil /enum-devices /connected
if ($LASTEXITCODE -ne 0) { throw "PnP enumeration failed (exit $LASTEXITCODE)." }
$observed = [regex]::Matches(($devices -join "`n"), '(?im)USB\\VID_1532&PID_(0A3F|0A4C|110E)(?:&[^\\\s]+)?\\[^\r\n]+')
$application = @($observed | Where-Object { $_.Groups[1].Value -ne '110E' })
$recovery = @($observed | Where-Object { $_.Groups[1].Value -eq '110E' })

[ordered]@{
    updater_sha256 = $digest.Hash.ToLowerInvariant()
    authenticode_status = $signature.Status.ToString()
    signer = $signer
    razer_signature_valid = ($signature.Status -eq 'Valid' -and $signer -match '^CN=Razer USA Ltd\.(,|$)')
    connected_application_product_ids = @($application | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    bootloader_110e_observed = ($recovery.Count -gt 0)
    independent_bootloader_entry_verified = $false
    stock_restore_after_application_failure_verified = $false
    scope = 'Read-only Windows PnP inventory and updater signature check'
} | ConvertTo-Json -Depth 3
