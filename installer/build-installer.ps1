param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$PublishDir = "publish\win-x64",
    [string]$Version = ""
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

Write-Host "==> Compiling dark-mode Inno Setup installer v$AppVersion with $iscc..." -ForegroundColor Cyan
& $iscc "/DMyAppVersion=$AppVersion" $IssFile
if ($LASTEXITCODE -ne 0) {
    throw "ISCC.exe failed with exit code $LASTEXITCODE"
}

$installerExe = Join-Path (Join-Path $PSScriptRoot "output") "WinPdf-Setup-$AppVersion-x64.exe"
if (-not (Test-Path $installerExe)) {
    $fallback = Get-ChildItem -Path (Join-Path $PSScriptRoot "output") -Filter "*.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($fallback) { $installerExe = $fallback.FullName }
}
if (Test-Path $installerExe) {
    $instItem = Get-Item $installerExe
    $instSizeMb = [math]::Round($instItem.Length / 1MB, 2)
    Write-Host ("==> Installer ready: {0} ({1:N2} MB)" -f $instItem.FullName, $instSizeMb) -ForegroundColor Green
}
