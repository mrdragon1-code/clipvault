# Builds and tests everything. Needs: Rust (msvc toolchain, pinned in core/rust-toolchain.toml),
# VS Build Tools (C++ and Windows SDK), Strawberry Perl (OpenSSL for SQLCipher), .NET 10 SDK.
#   .\build.ps1             Rust tests, .NET tests, publish
#   .\build.ps1 -Installer  also builds installer\Output\ClipVault-Setup-<version>.exe
param([switch]$Installer)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

function Step([string]$name, [scriptblock]$cmd) {
    Write-Host "==> $name" -ForegroundColor Cyan
    # Native tools write progress to stderr; only the exit code decides success.
    $ErrorActionPreference = 'Continue'
    & $cmd 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($code -ne 0) { throw "$name failed ($code)" }
}

Push-Location "$root\core"
try {
    Step 'Rust tests' { cargo test --release }
    Step 'Rust core DLL' { cargo build --release -p clipvault_ffi }
} finally { Pop-Location }

Step '.NET tests' { dotnet test "$root\tests\ClipVault.Tests" -c Release -p:SkipRustBuild=true }
$publish = "$root\src\ClipVault.App\bin\publish"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
Step 'Publish app' { dotnet publish "$root\src\ClipVault.App" -c Release -p:Platform=x64 -p:SkipRustBuild=true -o $publish }

if ($Installer) {
    $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { throw 'Inno Setup 6 not found (winget install JRSoftware.InnoSetup)' }
    Step 'Installer' { & $iscc "$root\installer\ClipVault.iss" }
}
