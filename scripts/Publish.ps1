param([string[]]$Runtimes = @('win-x64'), [string]$OutputDirectory = 'artifacts/publish')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    & (Join-Path $PSScriptRoot 'Get-Dependencies.ps1')
    foreach ($rid in $Runtimes) {
        # A temporary audit-feed outage must not fail publishing cached packages.
        # Keep auditing enabled and retain errors for reported vulnerabilities (NU1901-NU1904).
        dotnet publish Dorbit.ShareUSB.App/Dorbit.ShareUSB.App.csproj -c Release -r $rid --self-contained true -p:PublishSingleFile=true -p:WarningsNotAsErrors=NU1900 -o (Join-Path $OutputDirectory $rid)
        if ($LASTEXITCODE -ne 0) { throw "Publish failed: $rid" }
    }
} finally { Pop-Location }
