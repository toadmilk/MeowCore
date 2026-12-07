# Builds MeowCore and every Meow mod in this folder.
# Close the game first: it holds the DLLs open while it runs.
# Run from anywhere:  powershell -ExecutionPolicy Bypass -File build-all.ps1

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

# The game locks the DLLs while it runs, so refuse to start.
$game = Get-Process | Where-Object { $_.Path -and $_.Path -like "$(Split-Path $root)*" }
if ($game) {
    Write-Host "Melvor Idle 2 is running ($($game[0].ProcessName)). Close it and run this again." -ForegroundColor Red
    exit 1
}

# MeowCore first, then each mod against the MeowCore.dll it just built.
$projects = @(Get-Item (Join-Path $root 'MeowCore\MeowCore.csproj')) +
            @(Get-ChildItem $root -Directory | Where-Object Name -ne 'MeowCore' |
              ForEach-Object { Get-ChildItem $_.FullName -Filter *.csproj } | Sort-Object Name)

$failed = @()
foreach ($p in $projects) {
    Write-Host "`n=== $($p.BaseName) ===" -ForegroundColor Cyan
    # MeowCore is built first; the mods only reference it, so don't let each one rebuild it.
    if ($p.BaseName -eq 'MeowCore') { dotnet build $p.FullName -nologo -v:minimal }
    else { dotnet build $p.FullName -nologo -v:minimal -p:BuildProjectReferences=false }
    if ($LASTEXITCODE -ne 0) {
        $failed += $p.BaseName
        if ($p.BaseName -eq 'MeowCore') { break }   # the mods can't build without it
    }
}

Write-Host ''
if ($failed.Count -gt 0) {
    Write-Host "Failed: $($failed -join ', ')" -ForegroundColor Red
    exit 1
}
Write-Host "All $($projects.Count) built: $(($projects | ForEach-Object BaseName) -join ', ')" -ForegroundColor Green
