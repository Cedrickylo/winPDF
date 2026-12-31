<#
.SYNOPSIS
    Prepares a new WinPDF release: bumps Directory.Build.props, generates a CHANGELOG.md entry from git commits,
    optionally runs tests, commits, tags v<Version>, and optionally pushes to the remote.
.EXAMPLE
    .\scripts\new-release.ps1 -Bump patch -DryRun
.EXAMPLE
    .\scripts\new-release.ps1 -Version 1.0.8 -Push
.EXAMPLE
    .\scripts\new-release.ps1 -Bump minor
#>
param(
    [string]$Version = "",
    [ValidateSet("", "patch", "minor", "major")]
    [string]$Bump = "",
    [switch]$DryRun,
    [switch]$Push,
    [switch]$AllowDirty,
    [switch]$SkipTests,
    [string]$Remote = "origin",
    [string]$GitExe = ""
)

$ErrorActionPreference = "Stop"

function Resolve-GitExecutable {
    param([string]$ExplicitPath)
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath) -and (Test-Path $ExplicitPath)) {
        return $ExplicitPath
    }
    $cmd = Get-Command git -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @(
        "C:\Program Files\Git\cmd\git.exe",
        "C:\Program Files\Git\bin\git.exe",
        "C:\Program Files (x86)\Git\cmd\git.exe",
        "$env:LOCALAPPDATA\Programs\Git\cmd\git.exe",
        "$env:LOCALAPPDATA\Atlassian\SourceTree\git_local\cmd\git.exe",
        "$env:LOCALAPPDATA\Atlassian\SourceTree\git_local\bin\git.exe"
    )
    $found = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $found) {
        throw "git executable not found in PATH or standard install locations."
    }
    return $found
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
$PropsPath = Join-Path $RepoRoot "Directory.Build.props"
$ChangelogPath = Join-Path $RepoRoot "CHANGELOG.md"
$GeneratorScript = Join-Path $PSScriptRoot "generate-changelog-section.ps1"
$git = Resolve-GitExecutable -ExplicitPath $GitExe

if (-not (Test-Path $PropsPath)) {
    throw "Directory.Build.props not found at $PropsPath"
}

[xml]$propsXml = Get-Content -Path $PropsPath -Encoding utf8
$verNode = $propsXml.SelectSingleNode("//Version")
if (-not $verNode -or [string]::IsNullOrWhiteSpace($verNode.InnerText)) {
    throw "Could not read <Version> from Directory.Build.props."
}
$currentVersion = $verNode.InnerText.Trim().TrimStart('v', 'V')

# Resolve target version
$targetVersion = $Version.Trim().TrimStart('v', 'V')
if ([string]::IsNullOrWhiteSpace($targetVersion)) {
    $bumpKind = if ([string]::IsNullOrWhiteSpace($Bump)) { "patch" } else { $Bump.ToLowerInvariant() }
    $m = [regex]::Match($currentVersion, '^(\d+)\.(\d+)\.(\d+)')
    if (-not $m.Success) {
        throw "Current version '$currentVersion' is not a standard Major.Minor.Patch version; pass -Version explicitly."
    }
    $maj = [int]$m.Groups[1].Value
    $min = [int]$m.Groups[2].Value
    $pat = [int]$m.Groups[3].Value

    switch ($bumpKind) {
        "major" { $maj++; $min = 0; $pat = 0 }
        "minor" { $min++; $pat = 0 }
        default { $pat++ }
    }
    $targetVersion = "$maj.$min.$pat"
}

if ($targetVersion -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Invalid target version '$targetVersion'. Expected Semantic Versioning format like 1.0.8 or 1.1.0-beta.1."
}

$targetTag = "v$targetVersion"
$releaseDate = Get-Date -Format "yyyy-MM-dd"

Push-Location $RepoRoot
try {
    # Check if tag already exists
    $existingTag = & $git tag --list $targetTag
    if (-not [string]::IsNullOrWhiteSpace(($existingTag | Out-String).Trim())) {
        throw "Git tag '$targetTag' already exists."
    }

    if (-not $DryRun -and -not $AllowDirty) {
        $status = & $git status --porcelain
        if (-not [string]::IsNullOrWhiteSpace(($status | Out-String).Trim())) {
            throw "Working tree has uncommitted changes. Commit/stash them first or pass -AllowDirty."
        }
    }

    # Generate Keep-a-Changelog section from git commits since the last v* tag
    $sectionBody = (& $GeneratorScript -ToRef HEAD -ExcludeTag $targetTag -GitExe $git) | Out-String
    $sectionBody = $sectionBody.Trim()
    $newSection = "## [$targetVersion] - $releaseDate`n`n$sectionBody"

    Write-Host "==> Release plan: v$currentVersion -> $targetTag ($releaseDate)" -ForegroundColor Cyan
    Write-Host ""
    Write-Host $newSection
    Write-Host ""

    if ($DryRun) {
        Write-Host "==> DryRun enabled: no files, commits, or tags were modified." -ForegroundColor Yellow
        return
    }

    # 1. Update Directory.Build.props
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    $propsRaw = [System.IO.File]::ReadAllText($PropsPath)
    $propsUpdated = [regex]::Replace($propsRaw, '<Version>[^<]*</Version>', "<Version>$targetVersion</Version>")
    [System.IO.File]::WriteAllText($PropsPath, $propsUpdated, $utf8NoBom)
    Write-Host "==> Updated Directory.Build.props -> $targetVersion" -ForegroundColor Green

    # 2. Update CHANGELOG.md
    if (Test-Path $ChangelogPath) {
        $changelogRaw = [System.IO.File]::ReadAllText($ChangelogPath)
        $eol = if ($changelogRaw.Contains("`r`n")) { "`r`n" } else { "`n" }
        $normalizedNewSection = $newSection.Replace("`n", $eol)

        $escaped = [regex]::Escape($targetVersion)
        $existingPattern = "(?ms)^## \[$escaped\][^\r\n]*\r?\n.*?(?=^## \[|\z)"
        if ([regex]::IsMatch($changelogRaw, $existingPattern)) {
            $changelogUpdated = [regex]::Replace($changelogRaw, $existingPattern, ($normalizedNewSection + $eol + $eol), 1)
        } else {
            $firstHeadingMatch = [regex]::Match($changelogRaw, '(?m)^## \[')
            if ($firstHeadingMatch.Success) {
                $idx = $firstHeadingMatch.Index
                $changelogUpdated = $changelogRaw.Substring(0, $idx) + $normalizedNewSection + $eol + $eol + $changelogRaw.Substring($idx)
            } else {
                $changelogUpdated = $changelogRaw.TrimEnd() + $eol + $eol + $normalizedNewSection + $eol
            }
        }
        [System.IO.File]::WriteAllText($ChangelogPath, $changelogUpdated, $utf8NoBom)
    } else {
        $header = @(
            "# Changelog",
            "",
            "All notable changes to **WinPDF** are documented in this file.",
            "",
            "The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).",
            "",
            $newSection,
            ""
        ) -join "`n"
        [System.IO.File]::WriteAllText($ChangelogPath, $header, $utf8NoBom)
    }
    Write-Host "==> Updated CHANGELOG.md with [$targetVersion]" -ForegroundColor Green

    # 3. Verify build & tests before tagging
    if (-not $SkipTests) {
        Write-Host "==> Running tests for v$targetVersion..." -ForegroundColor Cyan
        & dotnet test WinPdf.slnx -c Release -p:Platform=x64 --verbosity minimal
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet test failed with exit code $LASTEXITCODE. Release commit and tag were NOT created."
        }
    }

    # 4. Commit and tag
    & $git add Directory.Build.props CHANGELOG.md
    if ($LASTEXITCODE -ne 0) { throw "git add failed." }

    & $git commit -m "chore(release): $targetTag"
    if ($LASTEXITCODE -ne 0) { throw "git commit failed." }

    & $git tag -a $targetTag -m "WinPDF $targetTag"
    if ($LASTEXITCODE -ne 0) { throw "git tag failed." }

    Write-Host "==> Created commit and tag $targetTag." -ForegroundColor Green

    # 5. Optional push
    $currentBranch = (& $git rev-parse --abbrev-ref HEAD).Trim()
    if ($Push) {
        Write-Host "==> Pushing $currentBranch and $targetTag to $Remote..." -ForegroundColor Cyan
        & $git push $Remote $currentBranch
        if ($LASTEXITCODE -ne 0) { throw "git push $Remote $currentBranch failed." }

        & $git push $Remote $targetTag
        if ($LASTEXITCODE -ne 0) { throw "git push $Remote $targetTag failed." }

        Write-Host "==> Pushed $currentBranch and $targetTag to $Remote." -ForegroundColor Green
    } else {
        Write-Host ""
        Write-Host "Next step to publish:" -ForegroundColor Yellow
        Write-Host "  git push $Remote $currentBranch"
        Write-Host "  git push $Remote $targetTag"
    }
}
finally {
    Pop-Location
}
