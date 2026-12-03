<#
.SYNOPSIS
    Syncs the canonical AudioForge SoundEngine into MusicForge's vendored copy.

.DESCRIPTION
    The canonical engine lives at:
        H:\AudioForge.SDK\AudioForge SoundEngine\src\Sound Engine

    This script mirrors it into:
        <repo>\src\Sound Engine

    VENDORED-COPY.md in the destination is preserved (it is not part of the
    canonical tree). Run with -Verify to only report drift, no copies.

.EXAMPLE
    .\tools\Sync-SoundEngine.ps1            # sync + report
    .\tools\Sync-SoundEngine.ps1 -Verify    # drift check only
#>
param(
    [string]$Canonical = "H:\AudioForge.SDK\AudioForge SoundEngine\src\Sound Engine",
    [string]$Dest = (Join-Path $PSScriptRoot "..\src\Sound Engine"),
    [switch]$Verify
)

$ErrorActionPreference = "Stop"
$destFull = (Resolve-Path $Dest).Path
$canonFull = (Resolve-Path $Canonical).Path

# Files that exist only in the vendored copy and must survive the mirror.
$keep = @("\VENDORED-COPY.md")

if (-not $Verify) {
    # Robocopy mirror: copy new/changed, delete extras (except $keep).
    # /XF can't exclude a single root file cleanly with /MIR, so copy first,
    # then delete destination files missing from source.
    robocopy $canonFull $destFull /E /NFL /NDL /NJH /NJS /NP | Out-Null
    $srcFiles = Get-ChildItem $canonFull -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
        ForEach-Object { $_.FullName.Substring($canonFull.Length) }
    Get-ChildItem $destFull -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
        ForEach-Object {
            $rel = $_.FullName.Substring($destFull.Length)
            if ($srcFiles -notcontains $rel -and $keep -notcontains $rel) {
                Remove-Item $_.FullName -Force
                Write-Host "removed stale: $rel"
            }
        }
}

# Verify pass: hash-compare every canonical file against the vendored copy.
$diffs = @()
Get-ChildItem $canonFull -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    ForEach-Object {
        $rel = $_.FullName.Substring($canonFull.Length)
        $p2 = Join-Path $destFull $rel
        if (-not (Test-Path $p2)) { $diffs += "MISSING: $rel"; return }
        if ((Get-FileHash $_.FullName -Algorithm MD5).Hash -ne
            (Get-FileHash $p2 -Algorithm MD5).Hash) { $diffs += "DIFFERS: $rel" }
    }

if ($diffs.Count -eq 0) {
    Write-Host "Engine in sync: vendored copy is identical to canonical."
} else {
    Write-Host "DRIFT DETECTED ($($diffs.Count) files):"
    $diffs | ForEach-Object { Write-Host "  $_" }
    if ($Verify) { exit 1 }
}
