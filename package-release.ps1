# Packs the built mods into a release zip: release\MeowCore-v<version>.zip
# Only what the game needs: each mod's DLL in its own folder, plus the README and licences.
# No source, project files, build output, settings or scripts. Build first (build-all.ps1).
# Run from anywhere:  powershell -ExecutionPolicy Bypass -File package-release.ps1 [-Version 1.2.0]

param([string]$Version = (Get-Date -Format 'yyyy.MM.dd'))

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

# Every mod is a folder with a .csproj; the game loads the DLL the build puts next to it.
$mods = Get-ChildItem $root -Directory | Where-Object Name -like 'Meow*' |
        Where-Object { Get-ChildItem $_.FullName -Filter *.csproj } | Sort-Object Name
if ($mods.Count -eq 0) { Write-Host 'No mods found.' -ForegroundColor Red; exit 1 }

$missing = @(); $stale = @()
foreach ($m in $mods) {
    $dll = Join-Path $m.FullName "$($m.Name).dll"
    if (-not (Test-Path $dll)) { $missing += $m.Name; continue }
    # source changed since the DLL was built: the zip would hold an old build
    $built = (Get-Item $dll).LastWriteTime
    $newer = Get-ChildItem $m.FullName -Recurse -Include *.cs, *.csproj |
             Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' -and $_.LastWriteTime -gt $built }
    if ($newer) { $stale += $m.Name }
}
if ($missing.Count -gt 0) {
    Write-Host "Not built yet: $($missing -join ', '). Run build-all.ps1 (with the game closed) first." -ForegroundColor Red
    exit 1
}
if ($stale.Count -gt 0) {
    Write-Host "Changed since last build: $($stale -join ', '). Run build-all.ps1 (with the game closed) first." -ForegroundColor Red
    exit 1
}

# Lay the files out as they go in <game>\mods\, then zip that.
$stage = Join-Path ([IO.Path]::GetTempPath()) "MeowRelease-$([guid]::NewGuid())"
New-Item -ItemType Directory $stage | Out-Null
try {
    foreach ($m in $mods) {
        $dir = New-Item -ItemType Directory (Join-Path $stage $m.Name)
        Copy-Item (Join-Path $m.FullName "$($m.Name).dll") $dir
    }
    Copy-Item (Join-Path $root 'README.md') $stage
    Copy-Item (Join-Path $root 'LICENSE') $stage
    # the Astrolabe UI kit (built into MeowCore.dll) is MIT: its licence goes with the binaries
    Copy-Item (Join-Path $root 'MeowCore\Kit\LICENSE') (Join-Path $stage 'LICENSE-Astrolabe-UI-Kit')

    $out = Join-Path $root 'release'
    New-Item -ItemType Directory -Force $out | Out-Null
    $zip = Join-Path $out "MeowCore-v$Version.zip"
    if (Test-Path $zip) { Remove-Item $zip -Confirm:$false }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip

    Write-Host "`nPackaged:" -ForegroundColor Cyan
    Get-ChildItem $stage -Recurse -File | ForEach-Object { '  ' + $_.FullName.Substring($stage.Length + 1) }
    Write-Host "`n$zip" -ForegroundColor Green
    Write-Host 'Players unzip it into <Melvor Idle 2>\mods\.'
}
finally {
    Remove-Item $stage -Recurse -Force -Confirm:$false
}
