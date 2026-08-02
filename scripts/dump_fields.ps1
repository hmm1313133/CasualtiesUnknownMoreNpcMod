param([string]$TypeName = 'PlayerCamera')
Add-Type -Path 'O:/SteamLibrary/steamapps/common/Casualties Unknown Demo/BepInEx/core/Mono.Cecil.dll'
$asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly('O:/SteamLibrary/steamapps/common/Casualties Unknown Demo/CasualtiesUnknown_Data/Managed/Assembly-CSharp.dll')
$t = $asm.MainModule.Types | Where-Object { $_.Name -eq $TypeName }
foreach ($f in $t.Fields) { Write-Output ($f.FieldType.Name + ' ' + $f.Name) }
