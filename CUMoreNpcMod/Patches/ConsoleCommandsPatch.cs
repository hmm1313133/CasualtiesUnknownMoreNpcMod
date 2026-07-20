using CUMoreNpcMod.DebugTools;
using HarmonyLib;

namespace CUMoreNpcMod.Patches;

/// <summary>
/// 在原生命令注册完成后追加 Mod 控制台命令。
/// 必须 Postfix：ConsoleScript.Start:148 只在 Commands.Count==0 时调用 RegisterAllCommands，
/// 若 Mod 抢先写入 Commands 会导致全部原生命令丢失。
/// </summary>
[HarmonyPatch(typeof(ConsoleScript), "RegisterAllCommands")]
internal static class ConsoleCommandsPatch
{
    private static void Postfix()
    {
        NpcConsoleCommands.Register();
    }
}
