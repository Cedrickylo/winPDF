<#
.SYNOPSIS
    Generates Keep-a-Changelog Markdown sections from git commits between the previous release tag and ToRef.
.DESCRIPTION
    Works with both Conventional Commits (feat:, fix:, perf:, refactor:, etc.) and plain commit subjects.
    Compatible with both Windows PowerShell 5.1 and PowerShell 7+.
#>
param(
    [string]$FromRef = "",
    [string]$ToRef = "HEAD",
    [string]$ExcludeTag = "",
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

function Format-BulletText {
    param(
        [string]$Scope,
        [string]$Description
    )
    $desc = $Description.Trim()
    if ($desc.Length -gt 0) {
        $desc = $desc.Substring(0, 1).ToUpperInvariant() + $desc.Substring(1)
    }
    if (-not [string]::IsNullOrWhiteSpace($Scope)) {
        $cleanScope = $Scope.Trim()
        $cleanScope = $cleanScope.Substring(0, 1).ToUpperInvariant() + $cleanScope.Substring(1)
        return "**$($cleanScope):** $desc"
    }
    return $desc
}

$git = Resolve-GitExecutable -ExplicitPath $GitExe

if ([string]::IsNullOrWhiteSpace($FromRef)) {
    $mergedTags = @(& $git tag --merged $ToRef --list "v*" --sort=-v:refname 2>$null)
    if ($LASTEXITCODE -eq 0 -and $mergedTags.Count -gt 0) {
        foreach ($t in $mergedTags) {
            $tagName = $t.Trim()
            if ([string]::IsNullOrWhiteSpace($tagName)) { continue }
            if (-not [string]::IsNullOrWhiteSpace($ExcludeTag) -and ($tagName -ieq $ExcludeTag.Trim())) {
                continue
            }
            $FromRef = $tagName
            break
        }
    }
}

$range = if (-not [string]::IsNullOrWhiteSpace($FromRef)) { "$FromRef..$ToRef" } else { $ToRef }
$subjects = @(& $git log $range --no-merges --pretty=format:%s 2>$null)
if ($LASTEXITCODE -ne 0) {
    $subjects = @()
}

$added = New-Object System.Collections.Generic.List[string]
$changed = New-Object System.Collections.Generic.List[string]
$fixed = New-Object System.Collections.Generic.List[string]
$removed = New-Object System.Collections.Generic.List[string]
$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

foreach ($raw in $subjects) {
    if ([string]::IsNullOrWhiteSpace($raw)) { continue }
    $subject = $raw.Trim()

    # Skip automated release/version bump commits and merge subjects
    if ($subject -match '^(?i)(chore(\(release\))?:\s*(release\s+)?v?\d+\.\d+|release\s+v?\d+\.\d+|bump\s+version|merge\s+)') {
        continue
    }

    $bucket = "changed"
    $scope = ""
    $desc = $subject

    # Parse Conventional Commits: type(scope)!: description
    $convMatch = [regex]::Match($subject, '^(?<type>[A-Za-z]+)(?:\((?<scope>[^)]+)\))?(?<breaking>!)?\s*:\s*(?<desc>.+)$')
    if ($convMatch.Success) {
        $type = $convMatch.Groups['type'].Value.ToLowerInvariant()
        $scope = $convMatch.Groups['scope'].Value
        $desc = $convMatch.Groups['desc'].Value

        switch ($type) {
            { $_ -in @('feat', 'feature', 'add') } { $bucket = "added" }
            { $_ -in @('fix', 'bug', 'bugfix', 'hotfix') } { $bucket = "fixed" }
            { $_ -in @('remove', 'removed', 'revert') } { $bucket = "removed" }
            default { $bucket = "changed" }
        }
    } else {
        # Heuristic categorization for standard non-conventional commit messages
        if ($subject -match '^(?i)(add|added|implement|implemented|introduce|introduced|support)\b') {
            $bucket = "added"
        } elseif ($subject -match '(?i)\b(fix|fixes|fixed|bugfix|hotfix|resolve|resolved|patch|patched)\b') {
            $bucket = "fixed"
        } elseif ($subject -match '^(?i)(remove|removed|delete|deleted|drop|dropped)\b') {
            $bucket = "removed"
        } else {
            $bucket = "changed"
        }
    }

    $formatted = Format-BulletText -Scope $scope -Description $desc
    if ([string]::IsNullOrWhiteSpace($formatted)) { continue }
    if (-not $seen.Add($formatted)) { continue }

    switch ($bucket) {
        "added"   { $added.Add($formatted) }
        "fixed"   { $fixed.Add($formatted) }
        "removed" { $removed.Add($formatted) }
        default   { $changed.Add($formatted) }
    }
}

$lines = New-Object System.Collections.Generic.List[string]

if ($added.Count -gt 0) {
    $lines.Add("### Added")
    foreach ($item in $added) { $lines.Add("- $item") }
    $lines.Add("")
}
if ($changed.Count -gt 0) {
    $lines.Add("### Changed")
    foreach ($item in $changed) { $lines.Add("- $item") }
    $lines.Add("")
}
if ($fixed.Count -gt 0) {
    $lines.Add("### Fixed")
    foreach ($item in $fixed) { $lines.Add("- $item") }
    $lines.Add("")
}
if ($removed.Count -gt 0) {
    $lines.Add("### Removed")
    foreach ($item in $removed) { $lines.Add("- $item") }
    $lines.Add("")
}

if ($lines.Count -eq 0) {
    $lines.Add("### Changed")
    $lines.Add("- Maintenance and stability improvements.")
}

($lines -join "`n").TrimEnd()
