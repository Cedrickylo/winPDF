param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$PublishDir = "publish\win-x64",
    [string]$Version = "",
    [ValidateSet("Online", "Offline", "All")]
    [string]$Variant = "Online",
    [string]$PrereqsDir = "",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$AppProj = Join-Path $RepoRoot "src\WinPdf.App\WinPdf.App.csproj"
$FullPublishDir = Join-Path $RepoRoot $PublishDir
$IssFile = Join-Path $PSScriptRoot "WinPdf.iss"

$PropsFile = Join-Path $RepoRoot "Directory.Build.props"
$AppVersion = $Version.Trim().TrimStart('v', 'V')
if ([string]::IsNullOrWhiteSpace($AppVersion)) {
    if (-not (Test-Path $PropsFile)) {
        throw "Directory.Build.props not found and no -Version parameter was specified."
    }
    [xml]$propsXml = Get-Content $PropsFile
    $verNode = $propsXml.SelectSingleNode("//Version")
    if (-not $verNode -or [string]::IsNullOrWhiteSpace($verNode.InnerText)) {
        throw "Could not read <Version> from Directory.Build.props and no -Version parameter was specified."
    }
    $AppVersion = $verNode.InnerText.Trim().TrimStart('v', 'V')
}

if (-not $SkipPublish) {
Write-Host "==> Cleaning previous publish output: $FullPublishDir" -ForegroundColor Cyan
if (Test-Path $FullPublishDir) {
    Remove-Item -Recurse -Force $FullPublishDir
}

Write-Host "==> Publishing WinPDF v$AppVersion ($Configuration, $Runtime, framework-dependent — uses shared Windows runtimes)..." -ForegroundColor Cyan
dotnet publish $AppProj `
    -c $Configuration `
    -r $Runtime `
    --no-self-contained `
    -p:Version=$AppVersion `
    -p:WindowsAppSDKSelfContained=false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $FullPublishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$WorkerProj = Join-Path $RepoRoot "src\WinPdf.Worker\WinPdf.Worker.csproj"
if (Test-Path $WorkerProj) {
    Write-Host "==> Publishing WinPdf.Worker (Native AOT PDF engine worker)..." -ForegroundColor Cyan
    $WorkerTempDir = Join-Path $RepoRoot "publish\worker-temp"
    if (Test-Path $WorkerTempDir) { Remove-Item -Recurse -Force $WorkerTempDir }
    dotnet publish $WorkerProj `
        -c $Configuration `
        -r $Runtime `
        -p:Version=$AppVersion `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $WorkerTempDir
    if ($LASTEXITCODE -ne 0) {
        throw "WinPdf.Worker publish failed with exit code $LASTEXITCODE"
    }
    Get-ChildItem -Path $WorkerTempDir -File | Where-Object { $_.Name -like "WinPdf.Worker*" } | ForEach-Object {
        Copy-Item -Force $_.FullName -Destination (Join-Path $FullPublishDir $_.Name)
    }
    Remove-Item -Recurse -Force $WorkerTempDir
}

$JobWorkerProj = Join-Path $RepoRoot "src\WinPdf.JobWorker\WinPdf.JobWorker.csproj"
if (Test-Path $JobWorkerProj) {
    Write-Host "==> Publishing WinPdf.JobWorker (framework-dependent export/OCR worker)..." -ForegroundColor Cyan
    $JobWorkerTempDir = Join-Path $RepoRoot "publish\jobworker-temp"
    if (Test-Path $JobWorkerTempDir) { Remove-Item -Recurse -Force $JobWorkerTempDir }
    dotnet publish $JobWorkerProj `
        -c $Configuration `
        -r $Runtime `
        --no-self-contained `
        -p:Version=$AppVersion `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $JobWorkerTempDir
    if ($LASTEXITCODE -ne 0) {
        throw "WinPdf.JobWorker publish failed with exit code $LASTEXITCODE"
    }
    Get-ChildItem -Path $JobWorkerTempDir -File | Where-Object { $_.Name -like "WinPdf.JobWorker*" } | ForEach-Object {
        Copy-Item -Force $_.FullName -Destination (Join-Path $FullPublishDir $_.Name)
    }
    Remove-Item -Recurse -Force $JobWorkerTempDir
}

$ShellExtProj = Join-Path $RepoRoot "src\WinPdf.ShellExt\WinPdf.ShellExt.csproj"
if (Test-Path $ShellExtProj) {
    Write-Host "==> Publishing WinPdf.ShellExt (File Explorer thumbnail provider)..." -ForegroundColor Cyan
    $ShellTempDir = Join-Path $RepoRoot "publish\shellext-temp"
    if (Test-Path $ShellTempDir) { Remove-Item -Recurse -Force $ShellTempDir }
    dotnet publish $ShellExtProj `
        -c $Configuration `
        -r $Runtime `
        --no-self-contained `
        -p:Version=$AppVersion `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $ShellTempDir
    if ($LASTEXITCODE -ne 0) {
        throw "WinPdf.ShellExt publish failed with exit code $LASTEXITCODE"
    }
    Get-ChildItem -Path $ShellTempDir -File | Where-Object { $_.Name -like "WinPdf.ShellExt*" } | ForEach-Object {
        Copy-Item -Force $_.FullName -Destination (Join-Path $FullPublishDir $_.Name)
    }
    Remove-Item -Recurse -Force $ShellTempDir
}

Write-Host "==> Verifying unused artifacts are excluded..." -ForegroundColor Cyan
$unexpectedDirs = @("runtimes\win-x86", "runtimes\win-arm64", "runtimes\win-arm64ec")
foreach ($d in $unexpectedDirs) {
    $p = Join-Path $FullPublishDir $d
    if (Test-Path $p) {
        Write-Warning "Found unexpected runtime directory: $d — removing to keep footprint minimal."
        Remove-Item -Recurse -Force $p
    }
}

$pdbFiles = Get-ChildItem -Path $FullPublishDir -Recurse -Filter "*.pdb"
foreach ($pdb in $pdbFiles) {
    Remove-Item -Force $pdb.FullName
}

Write-Host "==> Stripping unused transitive ML/DirectML/AI runtime binaries..." -ForegroundColor Cyan
$unusedPatterns = @(
    "onnxruntime.dll",
    "DirectML.dll",
    "Microsoft.ML.OnnxRuntime*",
    "Microsoft.Windows.AI*"
)
$removedBytes = 0
foreach ($pattern in $unusedPatterns) {
    Get-ChildItem -Path $FullPublishDir -Recurse -Include $pattern | ForEach-Object {
        $removedBytes += $_.Length
        Remove-Item -Force $_.FullName
    }
}
if ($removedBytes -gt 0) {
    Write-Host ("==> Removed {0:N2} MB of unused ML/AI binaries" -f ($removedBytes / 1MB)) -ForegroundColor Green
}

$pubSizeMb = [math]::Round(((Get-ChildItem $FullPublishDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 2)
Write-Host ("==> Published folder size: {0:N2} MB" -f $pubSizeMb) -ForegroundColor Green
} else {
    if (-not (Test-Path $FullPublishDir)) {
        throw "-SkipPublish was specified, but publish folder was not found: $FullPublishDir"
    }
    Write-Host "==> Skipping dotnet publish (reusing existing output: $FullPublishDir)" -ForegroundColor Yellow
}

$isccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    throw "Inno Setup 6 (ISCC.exe) not found."
}

$outputDir = Join-Path $PSScriptRoot "output"
$builtInstallers = @()

if ($Variant -in @("Online", "All")) {
    Write-Host "==> Compiling standard (online) Inno Setup installer v$AppVersion with $iscc..." -ForegroundColor Cyan
    & $iscc "/DMyAppVersion=$AppVersion" "/DBundlePrereqs=0" $IssFile
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC.exe failed for standard installer with exit code $LASTEXITCODE"
    }

    $onlineExe = Join-Path $outputDir "WinPdf-Setup-$AppVersion-x64.exe"
    if (-not (Test-Path $onlineExe)) {
        throw "Expected standard installer was not produced: $onlineExe"
    }
    $builtInstallers += Get-Item $onlineExe
}

if ($Variant -in @("Offline", "All")) {
    if ([string]::IsNullOrWhiteSpace($PrereqsDir)) {
        $fetchScript = Join-Path $PSScriptRoot "fetch-prereqs.ps1"
        if (-not (Test-Path $fetchScript)) {
            throw "Prerequisite fetcher script not found: $fetchScript"
        }
        $prereqInfo = & $fetchScript
        $dotNetPrereqPath = $prereqInfo.DotNetPath
        $winAppPrereqPath = $prereqInfo.WinAppRtPath
    } else {
        $resolvedPrereqsDir = if ([System.IO.Path]::IsPathRooted($PrereqsDir)) { $PrereqsDir } else { Join-Path $RepoRoot $PrereqsDir }
        if (-not (Test-Path $resolvedPrereqsDir)) {
            throw "Prereqs directory not found: $resolvedPrereqsDir"
        }
        $dotNetItem = Get-ChildItem -Path $resolvedPrereqsDir -File -Filter "windowsdesktop-runtime-11*-win-x64.exe" | Select-Object -First 1
        $winAppItem = Get-ChildItem -Path $resolvedPrereqsDir -File -Filter "WindowsAppRuntimeInstall*x64*.exe" | Select-Object -First 1
        if (-not $dotNetItem) {
            throw "Missing .NET 11 Desktop Runtime x64 installer (windowsdesktop-runtime-11*-win-x64.exe) in $resolvedPrereqsDir"
        }
        if (-not $winAppItem) {
            throw "Missing Windows App Runtime 2.x x64 installer (WindowsAppRuntimeInstall*x64*.exe) in $resolvedPrereqsDir"
        }
        $dotNetPrereqPath = $dotNetItem.FullName
        $winAppPrereqPath = $winAppItem.FullName
    }

    Write-Host "==> Compiling offline (bundled prereqs) Inno Setup installer v$AppVersion with $iscc..." -ForegroundColor Cyan
    & $iscc `
        "/DMyAppVersion=$AppVersion" `
        "/DBundlePrereqs=1" `
        "/DDotNetPrereqSource=$dotNetPrereqPath" `
        "/DWinAppRtPrereqSource=$winAppPrereqPath" `
        $IssFile
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC.exe failed for offline installer with exit code $LASTEXITCODE"
    }

    $offlineExe = Join-Path $outputDir "WinPdf-Setup-Offline-$AppVersion-x64.exe"
    if (-not (Test-Path $offlineExe)) {
        throw "Expected offline installer was not produced: $offlineExe"
    }
    $builtInstallers += Get-Item $offlineExe
}

foreach ($instItem in $builtInstallers) {
    $instSizeMb = [math]::Round($instItem.Length / 1MB, 2)
    Write-Host ("==> Installer ready: {0} ({1:N2} MB)" -f $instItem.FullName, $instSizeMb) -ForegroundColor Green
}
