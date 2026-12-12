param([string]$TypeName = 'PlayerCamera')
Add-Type -Path 'M:/SteamLibrary/steamapps/common/Casualties Unknown/BepInEx/core/Mono.Cecil.dll'
$asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly('M:/SteamLibrary/steamapps/common/Casualties Unknown/CasualtiesUnknown_Data/Managed/Assembly-CSharp.dll')
$t = $asm.MainModule.Types | Where-Object { $_.Name -eq $TypeName }
foreach ($f in $t.Fields) { Write-Output ($f.FieldType.Name + ' ' + $f.Name) }
