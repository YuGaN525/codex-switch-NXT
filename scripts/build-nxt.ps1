#requires -Version 7.4
[CmdletBinding()]
param([switch]$AllowUnsigned)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows) { throw 'Build this installer on Windows.' }
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$oldDiscovery = $env:CSC_IDENTITY_AUTO_DISCOVERY
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $PSNativeCommandUseErrorActionPreference = $true
    $env:TEMP = node -p "require('fs').realpathSync.native(require('os').tmpdir())"
    $env:TMP = $env:TEMP
    if ($AllowUnsigned) { $env:CSC_IDENTITY_AUTO_DISCOVERY = 'false' }

    $package = Get-Content -LiteralPath desktop/package.json -Raw | ConvertFrom-Json
    $version = $package.version
    if ($version -notmatch '^\d+\.\d+\.\d+$' -or $package.build.productName -cne 'codex-switch-NXT') {
        throw 'Unexpected product or version.'
    }
    $filename = "codex-switch-NXT-$version-x64-Setup.exe"
    $dest = Join-Path (Get-Location) 'desktop/release'
    $installer = Join-Path $dest $filename
    $backend = 'artifacts/backend/x64'
    if ((Test-Path -LiteralPath $installer) -or (Test-Path -LiteralPath $backend)) {
        throw 'Build from a fresh checkout so no previous installation package or backend files can be reused.'
    }

    pnpm --dir desktop install --frozen-lockfile
    python -B -m unittest discover -s companion -p 'test_*.py'
    dotnet test codex-account-switcher/CodexAccountSwitcher.Tests/CodexAccountSwitcher.Tests.csproj -c Release
    pnpm --dir desktop typecheck
    pnpm --dir desktop test
    pnpm --dir desktop exec electron-vite build
    dotnet publish codex-account-switcher/codex-account-switcher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false --output $backend --verbosity minimal
    pnpm --dir desktop exec electron-builder --win nsis --x64 --publish never

    foreach ($file in @($installer, (Join-Path $dest 'win-unpacked/codex-switch-NXT.exe'),
        (Join-Path $dest 'win-unpacked/resources/backend/Svichka.Worker.exe'))) {
        $info = (Get-Item -LiteralPath $file).VersionInfo
        if ($info.ProductName -cne 'codex-switch-NXT' -or $info.ProductVersion -notin @($version, "$version.0")) {
            throw "Incorrect product metadata for $file"
        }
        $signature = Get-AuthenticodeSignature -LiteralPath $file
        if ($signature.Status -ne 'Valid' -and !($AllowUnsigned -and $signature.Status -eq 'NotSigned')) {
            throw "Unexpected Authenticode status for $file"
        }
    }
    $hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $dest 'SHA256SUMS.txt'), "$hash  $filename`n", [Text.UTF8Encoding]::new($false))
    Write-Output "Built $installer"
    Write-Output "SHA-256 $hash"
} finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    $env:CSC_IDENTITY_AUTO_DISCOVERY = $oldDiscovery
    Pop-Location
}
