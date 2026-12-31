<#
.SYNOPSIS
    Downloads and verifies the official Microsoft x64 prerequisite installers needed
    to compile the WinPDF Offline installer.
.DESCRIPTION
    Stages the following redistributables into installer\prereqs\ (reusing cached files
    when their cryptographic hashes already match):
      1. Microsoft .NET 11 Desktop Runtime (x64)
      2. Microsoft Windows App Runtime 2.x (x64), matching Microsoft.WindowsAppSDK in WinPdf.App.csproj
.EXAMPLE
    .\installer\fetch-prereqs.ps1
.EXAMPLE
    .\installer\fetch-prereqs.ps1 -OutputDir installer\prereqs -Force
#>
param(
    [string]$OutputDir = "",
    [switch]$Force
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $PSScriptRoot "prereqs"
} elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $RepoRoot $OutputDir
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

function Get-WingetPackageInfo {
    param(
        [Parameter(Mandatory)]
        [string]$PackageId,
        [string]$Architecture = "x64"
    )

    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        return $null
    }

    try {
        $raw = & winget show --id $PackageId --exact --architecture $Architecture --accept-source-agreements 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $raw) {
            return $null
        }
        $text = ($raw | Out-String)
        $version = if ($text -match '(?m)^\s*Version:\s*(.+?)\s*$') { $Matches[1].Trim() } else { $null }
        $url = if ($text -match '(?m)^\s*Installer Url:\s*(\S+)\s*$') { $Matches[1].Trim() } else { $null }
        $sha256 = if ($text -match '(?m)^\s*Installer SHA256:\s*([0-9a-fA-F]{64})\s*$') { $Matches[1].Trim().ToLowerInvariant() } else { $null }
        return [pscustomobject]@{
            Version = $version
            Url     = $url
            Sha256  = $sha256
        }
    } catch {
        return $null
    }
}

function Test-FileHashMatch {
    param(
        [Parameter(Mandatory)]
        [string]$Path,
        [string]$Algorithm,
        [string]$ExpectedHash
    )

    if (-not (Test-Path $Path)) {
        return $false
    }
    if ([string]::IsNullOrWhiteSpace($ExpectedHash)) {
        return (Get-Item $Path).Length -gt 0
    }
    $actual = (Get-FileHash -Path $Path -Algorithm $Algorithm).Hash.ToLowerInvariant()
    return ($actual -eq $ExpectedHash.ToLowerInvariant())
}

function Invoke-VerifiedDownload {
    param(
        [Parameter(Mandatory)]
        [string]$DisplayName,
        [Parameter(Mandatory)]
        [string]$Url,
        [Parameter(Mandatory)]
        [string]$DestinationPath,
        [string]$HashAlgorithm = "",
        [string]$ExpectedHash = "",
        [switch]$ForceDownload
    )

    if (-not $ForceDownload -and (Test-Path $DestinationPath)) {
        if (Test-FileHashMatch -Path $DestinationPath -Algorithm $HashAlgorithm -ExpectedHash $ExpectedHash) {
            $sizeMb = [math]::Round((Get-Item $DestinationPath).Length / 1MB, 2)
            Write-Host ("==> Using cached {0}: {1} ({2:N2} MB)" -f $DisplayName, (Split-Path -Leaf $DestinationPath), $sizeMb) -ForegroundColor Green
            return
        }
        Write-Warning "Cached file '$(Split-Path -Leaf $DestinationPath)' failed hash verification; re-downloading."
        Remove-Item -Force $DestinationPath
    }

    $partPath = "$DestinationPath.part"
    if (Test-Path $partPath) {
        Remove-Item -Force $partPath
    }

    Write-Host "==> Downloading $DisplayName..." -ForegroundColor Cyan
    Write-Host "    URL: $Url" -ForegroundColor DarkGray

    $prevProgress = $ProgressPreference
    $ProgressPreference = 'SilentlyContinue'
    try {
        Invoke-WebRequest -Uri $Url -OutFile $partPath -UseBasicParsing -MaximumRedirection 10
    } finally {
        $ProgressPreference = $prevProgress
    }

    if (-not (Test-Path $partPath) -or (Get-Item $partPath).Length -eq 0) {
        throw "Downloaded file for $DisplayName is missing or empty."
    }

    if (-not [string]::IsNullOrWhiteSpace($ExpectedHash)) {
        $actualHash = (Get-FileHash -Path $partPath -Algorithm $HashAlgorithm).Hash.ToLowerInvariant()
        if ($actualHash -ne $ExpectedHash.ToLowerInvariant()) {
            Remove-Item -Force $partPath
            throw "$DisplayName failed $HashAlgorithm integrity verification. Expected: $ExpectedHash, Actual: $actualHash"
        }
        Write-Host ("    Verified {0}: {1}" -f $HashAlgorithm, $actualHash.Substring(0, 16) + "...") -ForegroundColor DarkGray
    }

    Move-Item -Force -Path $partPath -Destination $DestinationPath
    $sizeMb = [math]::Round((Get-Item $DestinationPath).Length / 1MB, 2)
    Write-Host ("==> Ready: {0} ({1:N2} MB)" -f (Split-Path -Leaf $DestinationPath), $sizeMb) -ForegroundColor Green
}

function Remove-StaleMatchingFiles {
    param(
        [Parameter(Mandatory)]
        [string]$Directory,
        [Parameter(Mandatory)]
        [string]$Pattern,
        [Parameter(Mandatory)]
        [string]$KeepFileName
    )

    Get-ChildItem -Path $Directory -File -Filter $Pattern -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne $KeepFileName } |
        ForEach-Object {
            Write-Host "    Removing outdated cached redistributable: $($_.Name)" -ForegroundColor DarkGray
            Remove-Item -Force $_.FullName
        }
}

# ------------------------------------------------------------------------------
# 1. Resolve .NET 11 Desktop Runtime (x64)
# ------------------------------------------------------------------------------
$dotNetVersion = $null
$dotNetUrl = $null
$dotNetHashAlg = ""
$dotNetHash = ""

try {
    $metaUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json"
    $meta = Invoke-RestMethod -Uri $metaUrl -TimeoutSec 20
    $latestVer = $meta.'latest-release'
    $release = $meta.releases | Where-Object { $_.'release-version' -eq $latestVer } | Select-Object -First 1
    if (-not $release) {
        $release = $meta.releases | Select-Object -First 1
    }
    if ($release -and $release.'windowsdesktop' -and $release.'windowsdesktop'.files) {
        $fileEntry = $release.'windowsdesktop'.files |
            Where-Object { $_.rid -eq 'win-x64' -and $_.name -like '*.exe' } |
            Select-Object -First 1
        if ($fileEntry -and $fileEntry.url) {
            $dotNetVersion = if ($release.'windowsdesktop'.version) { $release.'windowsdesktop'.version } else { $release.'release-version' }
            $dotNetUrl = $fileEntry.url
            if (-not [string]::IsNullOrWhiteSpace($fileEntry.hash)) {
                $dotNetHashAlg = "SHA512"
                $dotNetHash = $fileEntry.hash.Trim().ToLowerInvariant()
            }
        }
    }
} catch {
    Write-Warning "Could not query Microsoft .NET 11 release metadata directly ($($_.Exception.Message)); falling back to winget metadata."
}

if ([string]::IsNullOrWhiteSpace($dotNetUrl)) {
    $wgDotNet = Get-WingetPackageInfo -PackageId "Microsoft.DotNet.DesktopRuntime.11" -Architecture "x64"
    if ($wgDotNet -and -not [string]::IsNullOrWhiteSpace($wgDotNet.Url)) {
        $dotNetVersion = if ($wgDotNet.Version) { $wgDotNet.Version } else { "11.0" }
        $dotNetUrl = $wgDotNet.Url
        if (-not [string]::IsNullOrWhiteSpace($wgDotNet.Sha256)) {
            $dotNetHashAlg = "SHA256"
            $dotNetHash = $wgDotNet.Sha256
        }
    }
}

if ([string]::IsNullOrWhiteSpace($dotNetUrl)) {
    throw "Failed to resolve download URL for Microsoft .NET 11 Desktop Runtime (x64)."
}

$dotNetFileName = Split-Path -Leaf ([uri]$dotNetUrl).AbsolutePath
if ([string]::IsNullOrWhiteSpace($dotNetFileName) -or -not ($dotNetFileName -like "windowsdesktop-runtime-11*-win-x64.exe")) {
    $dotNetFileName = "windowsdesktop-runtime-$dotNetVersion-win-x64.exe"
}
$dotNetPath = Join-Path $OutputDir $dotNetFileName

Remove-StaleMatchingFiles -Directory $OutputDir -Pattern "windowsdesktop-runtime-11*-win-x64.exe" -KeepFileName $dotNetFileName
Invoke-VerifiedDownload `
    -DisplayName ".NET $dotNetVersion Desktop Runtime (x64)" `
    -Url $dotNetUrl `
    -DestinationPath $dotNetPath `
    -HashAlgorithm $dotNetHashAlg `
    -ExpectedHash $dotNetHash `
    -ForceDownload:$Force

# ------------------------------------------------------------------------------
# 2. Resolve Windows App Runtime 2.x (x64) matching Microsoft.WindowsAppSDK
# ------------------------------------------------------------------------------
$appCsprojPath = Join-Path $RepoRoot "src\WinPdf.App\WinPdf.App.csproj"
$sdkVersion = $null
if (Test-Path $appCsprojPath) {
    [xml]$csproj = Get-Content -Path $appCsprojPath -Encoding utf8
    $pkgNode = $csproj.SelectSingleNode("//PackageReference[@Include='Microsoft.WindowsAppSDK']")
    if ($pkgNode -and -not [string]::IsNullOrWhiteSpace($pkgNode.Version)) {
        $sdkVersion = $pkgNode.Version.Trim()
    }
}

$wgWinApp = Get-WingetPackageInfo -PackageId "Microsoft.WindowsAppRuntime.2" -Architecture "x64"
$winAppVersion = $sdkVersion
$winAppUrl = $null
$winAppHashAlg = ""
$winAppHash = ""

if (-not [string]::IsNullOrWhiteSpace($sdkVersion) -and $sdkVersion -match '^(\d+\.\d+)\.(\d+)') {
    $majorMinor = $Matches[1]
    $winAppUrl = "https://aka.ms/windowsappsdk/$majorMinor/$sdkVersion/windowsappruntimeinstall-x64.exe"
    if ($wgWinApp -and $wgWinApp.Version -eq $sdkVersion -and -not [string]::IsNullOrWhiteSpace($wgWinApp.Sha256)) {
        $winAppHashAlg = "SHA256"
        $winAppHash = $wgWinApp.Sha256
    }
}

if ([string]::IsNullOrWhiteSpace($winAppUrl) -and $wgWinApp -and -not [string]::IsNullOrWhiteSpace($wgWinApp.Url)) {
    $winAppVersion = if ($wgWinApp.Version) { $wgWinApp.Version } else { "2.x" }
    $winAppUrl = $wgWinApp.Url
    if (-not [string]::IsNullOrWhiteSpace($wgWinApp.Sha256)) {
        $winAppHashAlg = "SHA256"
        $winAppHash = $wgWinApp.Sha256
    }
}

if ([string]::IsNullOrWhiteSpace($winAppUrl)) {
    throw "Failed to resolve download URL for Microsoft Windows App Runtime 2.x (x64)."
}

$winAppFileName = if (-not [string]::IsNullOrWhiteSpace($winAppVersion)) {
    "WindowsAppRuntimeInstall-$winAppVersion-x64.exe"
} else {
    "WindowsAppRuntimeInstall-x64.exe"
}
$winAppPath = Join-Path $OutputDir $winAppFileName

Remove-StaleMatchingFiles -Directory $OutputDir -Pattern "WindowsAppRuntimeInstall*x64*.exe" -KeepFileName $winAppFileName
try {
    Invoke-VerifiedDownload `
        -DisplayName "Windows App Runtime $winAppVersion (x64)" `
        -Url $winAppUrl `
        -DestinationPath $winAppPath `
        -HashAlgorithm $winAppHashAlg `
        -ExpectedHash $winAppHash `
        -ForceDownload:$Force
} catch {
    if ($wgWinApp -and -not [string]::IsNullOrWhiteSpace($wgWinApp.Url) -and $wgWinApp.Url -ne $winAppUrl) {
        Write-Warning "Primary Windows App Runtime download failed ($($_.Exception.Message)); retrying with winget URL ($($wgWinApp.Version))."
        $winAppVersion = if ($wgWinApp.Version) { $wgWinApp.Version } else { $winAppVersion }
        $winAppFileName = "WindowsAppRuntimeInstall-$winAppVersion-x64.exe"
        $winAppPath = Join-Path $OutputDir $winAppFileName
        Remove-StaleMatchingFiles -Directory $OutputDir -Pattern "WindowsAppRuntimeInstall*x64*.exe" -KeepFileName $winAppFileName
        Invoke-VerifiedDownload `
            -DisplayName "Windows App Runtime $winAppVersion (x64)" `
            -Url $wgWinApp.Url `
            -DestinationPath $winAppPath `
            -HashAlgorithm $(if ($wgWinApp.Sha256) { "SHA256" } else { "" }) `
            -ExpectedHash $(if ($wgWinApp.Sha256) { $wgWinApp.Sha256 } else { "" }) `
            -ForceDownload:$Force
    } else {
        throw
    }
}

[pscustomobject]@{
    PrereqsDir        = $OutputDir
    DotNetVersion     = $dotNetVersion
    DotNetPath        = $dotNetPath
    DotNetFileName    = $dotNetFileName
    WinAppRtVersion   = $winAppVersion
    WinAppRtPath      = $winAppPath
    WinAppRtFileName  = $winAppFileName
}
