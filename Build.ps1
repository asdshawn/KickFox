<#
.SYNOPSIS
  Builds KickFox and produces ready-to-upload release assets.

.DESCRIPTION
  Uses the .NET SDK (`dotnet build KickFox.sln`) when installed, and falls back to the
  built-in .NET Framework 4.x compiler (`csc.exe`) on machines without an SDK.
  Signs Update.zip using either $env:KICKFOX_SIGNING_PRIVATE_KEY (CI) or $PrivateKeyPath (local).

.OUTPUTS
  dist\release\KickFoxInstaller.exe   Standalone installer (all program files embedded)
  dist\release\Update.zip             Auto-update package
  dist\release\Update.zip.sig         RSA-SHA256 signature of Update.zip
#>
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$PrivateKeyPath = (Join-Path $env:USERPROFILE ".kickfox\signing_private.xml"),
    [switch]$ForceCsc,
    [switch]$RequireSignature
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$sharedDir = Join-Path $PSScriptRoot "src\Shared"
$publicKeyPath = Join-Path $sharedDir "UpdatePublicKey.xml"
$appVersionPath = Join-Path $sharedDir "AppVersion.cs"

if (-not (Test-Path $publicKeyPath)) {
    throw "UpdatePublicKey.xml is missing at $publicKeyPath. Run .\New-SigningKey.ps1 once first."
}

$version = [regex]::Match((Get-Content $appVersionPath -Raw), 'Version = "([^"]+)"').Groups[1].Value
Write-Host "Building KickFox v$version ($Configuration)" -ForegroundColor Cyan

$dist = Join-Path $PSScriptRoot "dist"
$release = Join-Path $dist "release"
$staging = Join-Path $dist "update_staging"
Remove-Item $dist -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $release, $staging | Out-Null

# Detect .NET SDK (`dotnet --list-sdks` outputs installed SDK versions; a runtime-only host prints nothing)
$hasDotnetSdk = $false
if (-not $ForceCsc -and (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $sdks = @(& dotnet --list-sdks 2>$null | Where-Object { $_ -match '^\d+\.' })
    if ($sdks.Count -gt 0) { $hasDotnetSdk = $true }
}

if ($hasDotnetSdk) {
    Write-Host "Toolchain: .NET SDK ($($sdks[-1].Split(' ')[0]))" -ForegroundColor DarkCyan
    & dotnet build (Join-Path $PSScriptRoot "KickFox.sln") -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }

    $builtKickFox     = Join-Path $PSScriptRoot "src\KickFox\bin\$Configuration\KickFox.exe"
    $builtService     = Join-Path $PSScriptRoot "src\KickFoxService\bin\$Configuration\KickFoxService.exe"
    $builtUninstaller = Join-Path $PSScriptRoot "src\KickFoxUninstaller\bin\$Configuration\KickFoxUninstaller.exe"
    $builtUpdater     = Join-Path $PSScriptRoot "src\KickFoxUpdater\bin\$Configuration\Updater.exe"
    $builtInstaller   = Join-Path $PSScriptRoot "src\KickFoxInstaller\bin\$Configuration\KickFoxInstaller.exe"
}
else {
    $csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (-not (Test-Path $csc)) { throw "Neither .NET SDK nor built-in C# compiler ($csc) was found." }
    Write-Host "Toolchain: Built-in .NET Framework csc.exe (fallback mode)" -ForegroundColor DarkCyan

    $binOut = Join-Path $dist "bin"
    New-Item -ItemType Directory -Force $binOut | Out-Null

    function Invoke-Csc([string[]]$cscArgs) {
        & $csc /nologo /optimize+ @cscArgs
        if ($LASTEXITCODE -ne 0) { throw "Compilation failed: $($cscArgs[-1])" }
    }

    $common  = "$sharedDir\AppVersion.cs", "$sharedDir\Shared.cs", "$sharedDir\Telemetry.cs"
    $setup   = "$sharedDir\ServiceSetup.cs"
    $refs    = "/r:System.Web.Extensions.dll", "/r:System.ServiceProcess.dll"
    $icons   = "IconNormal.ico", "IconKickA.ico", "IconKickB.ico", "IconFatal.ico" | ForEach-Object { "/res:$sharedDir\$_,$_" }
    $winIcon = "/win32icon:$sharedDir\icon.ico"

    $builtKickFox     = Join-Path $binOut "KickFox.exe"
    $builtService     = Join-Path $binOut "KickFoxService.exe"
    $builtUpdater     = Join-Path $binOut "Updater.exe"
    $builtUninstaller = Join-Path $binOut "KickFoxUninstaller.exe"
    $builtInstaller   = Join-Path $binOut "KickFoxInstaller.exe"

    Write-Host "Compiling KickFox.exe (dashboard & tray, unelevated)..."
    Invoke-Csc (@("/target:winexe", $winIcon, "/win32manifest:$sharedDir\User.manifest", "/res:$publicKeyPath,UpdatePublicKey.xml") + $refs + $icons +
                @("/out:$builtKickFox") + $common + @($setup, "$sharedDir\UpdateVerifier.cs", "src\KickFox\DashboardControls.cs", "src\KickFox\KickFoxApp.cs"))

    Write-Host "Compiling KickFoxService.exe (Windows service)..."
    Invoke-Csc (@("/target:exe", $winIcon, "/r:System.Management.dll") + $refs + @("/out:$builtService") + $common + @("src\KickFoxService\NativeNetwork.cs", "src\KickFoxService\KickFoxService.cs"))

    Write-Host "Compiling Updater.exe..."
    Invoke-Csc (@("/target:winexe", $winIcon, "/win32manifest:$sharedDir\Admin.manifest", "/res:$publicKeyPath,UpdatePublicKey.xml",
                  "/r:System.IO.Compression.dll", "/r:System.IO.Compression.FileSystem.dll") + $refs +
                @("/out:$builtUpdater") + $common + @($setup, "$sharedDir\UpdateVerifier.cs", "src\KickFoxUpdater\Updater.cs"))

    Write-Host "Compiling KickFoxUninstaller.exe..."
    Invoke-Csc (@("/target:winexe", $winIcon, "/win32manifest:$sharedDir\Admin.manifest") + $refs +
                @("/out:$builtUninstaller") + $common + @($setup, "src\KickFoxUninstaller\KickFoxUninstaller.cs"))

    Write-Host "Compiling KickFoxInstaller.exe (with embedded payload)..."
    $payload = @(
        "/res:$builtKickFox,payload.KickFox.exe",
        "/res:$builtService,payload.KickFoxService.exe",
        "/res:$builtUninstaller,payload.KickFoxUninstaller.exe",
        "/res:$builtUpdater,payload.Updater.exe"
    )
    Invoke-Csc (@("/target:winexe", $winIcon, "/win32manifest:$sharedDir\Admin.manifest") + $refs + $payload +
                @("/out:$builtInstaller") + $common + @($setup, "src\KickFoxInstaller\KickFoxInstaller.cs"))
}

# ── Package Release Assets ───────────────────────────────────────
foreach ($f in $builtKickFox, $builtService, $builtUninstaller, $builtUpdater, $builtInstaller) {
    if (-not (Test-Path $f)) { throw "Expected build output missing: $f" }
}

Copy-Item $builtInstaller (Join-Path $release "KickFoxInstaller.exe")
Copy-Item $builtKickFox, $builtService, $builtUninstaller $staging
# Shipped as Updater.new.exe: a running Updater.exe can't overwrite itself, so the service
# swaps the new updater in once the old one has exited.
Copy-Item $builtUpdater (Join-Path $staging "Updater.new.exe")

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = Join-Path $release "Update.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($staging, $zip)
Remove-Item $staging -Recurse -Force

# ── Sign Update.zip ──────────────────────────────────────────────
$privateKeyXml = $null
if (-not [string]::IsNullOrWhiteSpace($env:KICKFOX_SIGNING_PRIVATE_KEY)) {
    $privateKeyXml = $env:KICKFOX_SIGNING_PRIVATE_KEY.Trim()
}
elseif (Test-Path $PrivateKeyPath) {
    $privateKeyXml = (Get-Content $PrivateKeyPath -Raw).Trim()
}

if (-not [string]::IsNullOrEmpty($privateKeyXml)) {
    $csp = New-Object System.Security.Cryptography.CspParameters 24
    $rsa = New-Object System.Security.Cryptography.RSACryptoServiceProvider -ArgumentList $csp
    $rsa.PersistKeyInCsp = $false
    try {
        $rsa.FromXmlString($privateKeyXml)
        $publicXml = (Get-Content $publicKeyPath -Raw).Trim()
        if ($rsa.ToXmlString($false) -ne $publicXml) { throw "The private key does not match src\Shared\UpdatePublicKey.xml." }
        $bytes = [IO.File]::ReadAllBytes($zip)
        $sig = $rsa.SignData($bytes, [object]"SHA256")
        if (-not $rsa.VerifyData($bytes, [object]"SHA256", $sig)) { throw "Self-verification of the signature failed." }
        [IO.File]::WriteAllText("$zip.sig", [Convert]::ToBase64String($sig))
        Write-Host "Update.zip signed." -ForegroundColor Green
    }
    finally { $rsa.Dispose() }
}
elseif ($RequireSignature) {
    throw "Signing private key is required (-RequireSignature), but neither KICKFOX_SIGNING_PRIVATE_KEY nor $PrivateKeyPath was provided."
}
else {
    Write-Warning "Signing private key not available. Update.zip.sig was NOT created (set KICKFOX_SIGNING_PRIVATE_KEY or place key at $PrivateKeyPath)."
}

Write-Host ""
Write-Host "Build successful: KickFox v$version" -ForegroundColor Cyan
Write-Host "  Release assets : $release  (tag: v$version)"
