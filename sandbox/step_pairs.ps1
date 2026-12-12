# Counts how many diagonal step opportunities the surface graph refuses to chain.
# Reads exported CUMP map files directly (no sandbox build involved).
# Rules mirrored from WorldGrid / SurfaceGraph:
#   standable(x,y)  = air at (x,y) AND solid at (x,y-1) AND >=3 air cells from y upward
#   crouchOnly(x,y) = standable AND <6 air cells from y upward
#   StepPassable step-up (x,y)->(x+1,y+1): requires air at (x, y+3)   [origin column, lifted body]
#   StepPassable step-down (x,y)->(x+1,y-1): requires air at (x+1, y+2) [destination column]
# NOTE: building colliders are NOT rasterized here, so passable counts are slightly optimistic
#       on layers with many buildings (the game treats them as solid).
# NOTE: ASCII only - PowerShell 5.1 reads .ps1 without BOM as ANSI.

param(
    [string]$MapDir = 'M:\SteamLibrary\steamapps\common\Casualties Unknown\BepInEx',
    [string[]]$Layers = @()
)

$ErrorActionPreference = 'Stop'

function Read-Map([string]$path) {
    $fs = [System.IO.File]::OpenRead($path)
    try {
        $gz = New-Object System.IO.Compression.GZipStream($fs, [System.IO.Compression.CompressionMode]::Decompress)
        $br = New-Object System.IO.BinaryReader($gz)
        $magic = $br.ReadBytes(4)
        if ($magic[0] -ne 67 -or $magic[1] -ne 85 -or $magic[2] -ne 77 -or $magic[3] -ne 80) { throw "not a CUMP file: $path" }
        $ver = $br.ReadInt32()
        if ($ver -ne 1) { throw "unsupported version $ver" }
        $w = $br.ReadInt32(); $h = $br.ReadInt32()
        [void]$br.ReadSingle(); [void]$br.ReadSingle()      # halfWidth / halfHeight
        $layer = $br.ReadInt32(); [void]$br.ReadInt32()    # biomeDepth / amountOfLayers
        [void]$br.ReadInt32(); [void]$br.ReadInt32()       # chunkWidth / chunkHeight
        $nFlags = $br.ReadInt32()
        for ($i = 0; $i -lt $nFlags; $i++) { [void]$br.ReadUInt16(); [void]$br.ReadSingle(); [void]$br.ReadBoolean() }
        $blockBytes = $br.ReadInt32()
        $buf = $br.ReadBytes($blockBytes)
        $solid = New-Object 'bool[]' ($w * $h)
        for ($i = 0; $i -lt $w * $h; $i++) { $solid[$i] = ($buf[$i * 2] -ne 0) -or ($buf[$i * 2 + 1] -ne 0) }
        return [pscustomobject]@{ W = $w; H = $h; Layer = $layer; Solid = $solid }
    } finally { $fs.Dispose() }
}

$files = Get-ChildItem -Path $MapDir -Filter 'CUMoreNpcMod_map_layer*.bin' -File |
    Group-Object { if ($_.Name -match 'layer(\d+)_') { [int]$Matches[1] } else { -1 } } |
    ForEach-Object { $_.Group | Sort-Object LastWriteTime -Descending | Select-Object -First 1 } |
    Sort-Object { if ($_.Name -match 'layer(\d+)_') { [int]$Matches[1] } else { 999 } }

foreach ($f in $files) {
    $layerNo = if ($f.Name -match 'layer(\d+)_') { [int]$Matches[1] } else { -1 }
    if ($Layers.Count -gt 0 -and ($Layers -notcontains $layerNo)) { continue }

    $m = Read-Map $f.FullName
    $w = $m.W; $h = $m.H; $solid = $m.Solid

    # airRun[i] = consecutive air cells from (x,y) upward, including (x,y)
    $airRun = New-Object 'int[]' ($w * $h)
    for ($x = 0; $x -lt $w; $x++) {
        $run = 0
        $base = $x * $h
        for ($y = $h - 1; $y -ge 0; $y--) {
            if ($solid[$base + $y]) { $run = 0 } else { $run++ }
            $airRun[$base + $y] = $run
        }
    }

    $stand = New-Object 'bool[]' ($w * $h)
    $crouch = New-Object 'bool[]' ($w * $h)
    $nStand = 0; $nCrouch = 0
    for ($x = 0; $x -lt $w; $x++) {
        $base = $x * $h
        for ($y = 1; $y -lt $h; $y++) {
            $i = $base + $y
            if ($solid[$i]) { continue }
            if (-not $solid[$i - 1]) { continue }
            $r = $airRun[$i]
            if ($r -ge 3) {
                $stand[$i] = $true; $nStand++
                if ($r -lt 6) { $crouch[$i] = $true; $nCrouch++ }
            }
        }
    }

    # step-up pairs (x,y) -> (x+1,y+1)
    $upTotal = 0; $upPass = 0; $upFail = 0; $upFailLow = 0; $upPassLow = 0
    $steep = 0; $steepLow = 0
    $downTotal = 0; $downPass = 0; $downFail = 0
    $level = 0
    for ($x = 0; $x -lt $w - 1; $x++) {
        $base = $x * $h; $nb = $base + $h
        for ($y = 1; $y -lt $h - 3; $y++) {
            $i = $base + $y
            if (-not $stand[$i]) { continue }
            if ($stand[$nb + $y]) { $level++ }
            # step up
            $j = $nb + $y + 1
            if ($stand[$j]) {
                $upTotal++
                $low = $crouch[$i] -and $crouch[$j]
                if (-not $solid[$base + $y + 3]) { $upPass++; if ($low) { $upPassLow++ } }
                else { $upFail++; if ($low) { $upFailLow++ } }
            }
            # steep (+2): no Walk edge exists by design
            $k = $nb + $y + 2
            if ($y + 2 -lt $h -and $stand[$k]) { $steep++; if ($crouch[$i] -and $crouch[$k]) { $steepLow++ } }
            # step down
            $d = $nb + $y - 1
            if ($y - 1 -ge 1 -and $stand[$d]) {
                $downTotal++
                if (-not $solid[$nb + $y + 2]) { $downPass++ } else { $downFail++ }
            }
        }
    }

    [pscustomobject]@{
        layer      = $layerNo
        standable  = $nStand
        crouchOnly = $nCrouch
        upPairs    = $upTotal
        upPass     = $upPass
        upFail     = $upFail
        upFailLow  = $upFailLow
        upPassLow  = $upPassLow
        steep      = $steep
        steepLow   = $steepLow
        downPairs  = $downTotal
        downFail   = $downFail
        levelPairs = $level
    }
}
