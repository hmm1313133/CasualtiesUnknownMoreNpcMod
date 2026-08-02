param(
    [string]$TypeName = 'PlayerCamera',
    [string]$MethodName = 'HandleInput',
    [string]$FindString = ''
)
Add-Type -Path 'O:/SteamLibrary/steamapps/common/Casualties Unknown Demo/BepInEx/core/Mono.Cecil.dll'
$asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly('O:/SteamLibrary/steamapps/common/Casualties Unknown Demo/CasualtiesUnknown_Data/Managed/Assembly-CSharp.dll')

function Format-Instr($i) {
    $op = $i.Operand
    if ($null -eq $op) { $s = '' }
    elseif ($op -is [Mono.Cecil.MethodReference]) { $s = $op.DeclaringType.Name + '::' + $op.Name }
    elseif ($op -is [Mono.Cecil.FieldReference]) { $s = $op.DeclaringType.Name + '::' + $op.Name }
    elseif ($op -is [Mono.Cecil.TypeReference]) { $s = 'type:' + $op.Name }
    elseif ($op -is [string]) { $s = '"' + $op + '"' }
    elseif ($op -is [Mono.Cecil.Cil.Instruction]) { $s = 'IL_' + $op.Offset.ToString('X4') }
    elseif ($op -is [Mono.Cecil.Cil.Instruction[]]) { $s = 'switch' }
    else { $s = [string]$op }
    return ('IL_' + $i.Offset.ToString('X4') + ': ' + $i.OpCode.ToString() + ' ' + $s)
}

if ($FindString -ne '') {
    foreach ($t in $asm.MainModule.Types) {
        foreach ($m in $t.Methods) {
            if (-not $m.HasBody) { continue }
            foreach ($i in $m.Body.Instructions) {
                if ($i.Operand -is [string] -and $i.Operand -eq $FindString) {
                    Write-Output ($t.Name + '::' + $m.Name)
                    break
                }
            }
        }
    }
    return
}

$t = $asm.MainModule.Types | Where-Object { $_.Name -eq $TypeName }
$methods = $t.Methods | Where-Object { $_.Name -eq $MethodName }
foreach ($m in $methods) {
    Write-Output ("=== " + $m.FullName + " ===")
    foreach ($i in $m.Body.Instructions) { Write-Output (Format-Instr $i) }
}
