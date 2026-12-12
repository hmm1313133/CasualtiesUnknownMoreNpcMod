param(
    [string]$TypeName,
    [string]$MethodName
)
Add-Type -Path 'M:/SteamLibrary/steamapps/common/Casualties Unknown/BepInEx/core/Mono.Cecil.dll'
$asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly('M:/SteamLibrary/steamapps/common/Casualties Unknown/CasualtiesUnknown_Data/Managed/Assembly-CSharp.dll')
$t = $asm.MainModule.Types | Where-Object { $_.Name -eq $TypeName }
foreach ($m in $t.Methods) {
    if ($m.Name -like $MethodName) {
        $params = ($m.Parameters | ForEach-Object { $_.ParameterType.Name + ' ' + $_.Name }) -join ', '
        Write-Output ($m.ReturnType.Name + ' ' + $t.Name + '::' + $m.Name + '(' + $params + ')')
    }
}
