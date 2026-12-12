# Unified per-layer simulation.
# Scans MapDir for CUMoreNpcMod_map_layer*.bin (newest file per layer), then for each layer runs
#   bench (whole-layer edge building) and exec (plan + executor replay).
# Logs go to out_layers\layer{N}_{bench,exec}.log, artifacts to out_layers\layer{N}_{bench,exec}.
# NOTE: keep this file ASCII-only. PowerShell 5.1 reads .ps1 as ANSI when there is no BOM.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File .\run_all_maps.ps1
#   powershell -ExecutionPolicy Bypass -File .\run_all_maps.ps1 -ExecRegion 128 -Pairs 30

param(
    [string]$MapDir = 'M:\SteamLibrary\steamapps\common\Casualties Unknown\BepInEx',
    [string]$OutRoot = 'L:\CasualtiesUnknownMoreNpcMod\sandbox\out_layers',
    [int]$BenchRegion = 4000,
    [int]$ExecRegion = 4000,
    [int]$Pairs = 20,
    [int]$MaxFrames = 2500
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $here 'NavSandbox.csproj'

if (-not (Test-Path $MapDir)) { Write-Output ("map dir not found: {0}" -f $MapDir); exit 1 }

$maps = Get-ChildItem -Path $MapDir -Filter 'CUMoreNpcMod_map_layer*.bin' -File |
    Group-Object { if ($_.Name -match 'layer(\d+)_') { $Matches[1] } else { 'unknown' } } |
    ForEach-Object { $_.Group | Sort-Object LastWriteTime -Descending | Select-Object -First 1 } |
    Sort-Object Name

if (-not $maps) { Write-Output ("no map files in: {0}" -f $MapDir); exit 1 }

New-Item -ItemType Directory -Force -Path $OutRoot | Out-Null

foreach ($m in $maps) {
    $layer = if ($m.Name -match 'layer(\d+)_') { $Matches[1] } else { 'unknown' }
    $benchOut = Join-Path $OutRoot ("layer{0}_bench" -f $layer)
    $execOut = Join-Path $OutRoot ("layer{0}_exec" -f $layer)
    $benchLog = Join-Path $OutRoot ("layer{0}_bench.log" -f $layer)
    $execLog = Join-Path $OutRoot ("layer{0}_exec.log" -f $layer)

    Write-Output ("=== layer {0}: {1} ({2} bytes, {3}) ===" -f $layer, $m.Name, $m.Length, $m.LastWriteTime)

    $benchText = & dotnet run --project $proj -c Release --no-launch-profile -- bench --map $m.FullName --region $BenchRegion --out $benchOut 2>&1
    $benchText | Out-File -FilePath $benchLog -Encoding utf8
    $benchText | Select-Object -Last 6

    $execText = & dotnet run --project $proj -c Release --no-launch-profile -- exec --map $m.FullName --region $ExecRegion --pairs $Pairs --maxframes $MaxFrames --out $execOut 2>&1
    $execText | Out-File -FilePath $execLog -Encoding utf8
    $execText | Select-Object -Last 10
}

Write-Output ''
Write-Output ("logs and artifacts: {0}" -f $OutRoot)
