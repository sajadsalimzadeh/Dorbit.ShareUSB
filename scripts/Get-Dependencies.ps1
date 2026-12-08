param()
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path $PSScriptRoot -Parent
$resources = Join-Path $root 'Dorbit.ShareUSB.App/Resources'
New-Item -ItemType Directory -Force $resources | Out-Null
$packages = @(
    @('dorssel/usbipd-win','v5.3.0','usbipd-win_5.3.0_x64.msi','1c984914aec944de19b64eff232421439629699f8138e3ddc29301175bc6d938'),
    @('dorssel/usbipd-win','v5.3.0','usbipd-win_5.3.0_arm64.msi','efd7c4eb99b144c1623e616064a7b262f83d0994b0d7fde16c95d4b07528b24d'),
    @('vadimgrn/usbip-win2','v.0.9.8.1','USBip-0.9.8.1-x64.exe','38cad6d4432b52d5bb9409d9ad03b72fdffc4ada4cd3a48fbeca1a2752a8518a'),
    @('vadimgrn/usbip-win2','v.0.9.8.1','USBip-0.9.8.1-arm64.exe','cab7ff97f79275eeb5c5b8bb2eb3111ff6b6c4eead07d9bec9be5bd1e3a35800')
)
foreach ($package in $packages) {
    $file = Join-Path $resources $package[2]
    if (-not (Test-Path -LiteralPath $file)) {
        Invoke-WebRequest "https://github.com/$($package[0])/releases/download/$($package[1])/$($package[2])" -OutFile $file -UseBasicParsing
    }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -ne $package[3]) { throw "Checksum mismatch: $file" }
    Write-Output "Verified $($package[2])"
}
