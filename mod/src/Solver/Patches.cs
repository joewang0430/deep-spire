using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;

namespace DeepSpire.Solver;

/// The few changes made to game code. All of them act only during a search (Board.Blind); otherwise the game runs its original code.
public static class Patches
{
    public static bool Installed;
    public static int HookSites;

    private static MethodInfo _isCombatEnding = null!;
    private static PropertyInfo _pendingLoss = null!, _isInProgress = null!;
    private static readonly Task<bool> True = Task.FromResult(true);

    public static void Install()
    {
        if (Installed) return;
        Harmony h = new Harmony("DeepSpire.Solver");
        Type cm = typeof(CombatManager);
        Type ts = cm.Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState", throwOnError: true)!;
        _isCombatEnding = Need(AccessTools.Method(cm, "IsCombatEnding", new[] { ts }), "CombatManager.IsCombatEnding");
        _pendingLoss = Need(AccessTools.Property(ts, "PendingLoss"), "CombatTurnState.PendingLoss");
        _isInProgress = Need(AccessTools.Property(ts, "IsInProgress"), "CombatTurnState.IsInProgress");

        h.Patch(Need(AccessTools.Method(cm, "CheckWinCondition", new[] { ts }), "CombatManager.CheckWinCondition"),
            prefix: new HarmonyMethod(typeof(Patches), nameof(CheckWinPrefix)));
        h.Patch(Need(AccessTools.Method(typeof(ActionExecutor), "WaitForUnpause"), "ActionExecutor.WaitForUnpause"),
            prefix: new HarmonyMethod(typeof(Patches), nameof(ExecutorUnpausePrefix)));
        h.Patch(Need(AccessTools.Method(typeof(ActionQueueSynchronizer), "GetHookActionForId"), "ActionQueueSynchronizer.GetHookActionForId"),
            transpiler: new HarmonyMethod(typeof(Patches), nameof(HookTranspiler)));
        if (HookSites != 1) throw new InvalidOperationException("GetHookActionForId: expected 1 ContinueWith call, found " + HookSites);
        Installed = true;
    }

    private static T Need<T>(T? x, string name) where T : class => x ?? throw new InvalidOperationException("game member not found: " + name);

    /// The combat-over check. On a win the original function hands out rewards, writes the save file and records achievements;
    /// none of that may happen during a search, so this only records "won/lost", marks the combat as over and skips the original.
    private static bool CheckWinPrefix(CombatManager __instance, object[] __args, ref Task<bool> __result)
    {
        if (!Board.Blind) return true;
        object turnState = __args[0];
        if (_pendingLoss.GetValue(turnState) != null) Board.S.Outcome = 2;
        else if ((bool)_isCombatEnding.Invoke(__instance, new[] { turnState })!) Board.S.Outcome = 1;
        else return true;   // not over: the original runs as usual
        _isInProgress.SetValue(turnState, false);
        __result = True;
        return false;
    }

    /// While the executor is paused, the original wakes every 50 ms under TestMode to look again. A search must not leave a timer behind
    /// (it would wake after the restore and continue a simulation that is already void), so this records "stuck" and lets it wait forever.
    private static bool ExecutorUnpausePrefix(ActionExecutor __instance, ref Task __result)
    {
        if (!Board.Blind || !__instance.IsPaused) return true;
        Board.S.Stuck ??= "executor paused";
        __result = new TaskCompletionSource().Task;
        return false;
    }

    /// The original attaches a callback with ContinueWith, which runs on another thread-pool thread. During a search it runs immediately on the current thread instead.
    private static IEnumerable<CodeInstruction> HookTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo original = typeof(Task).GetMethod(nameof(Task.ContinueWith), new[] { typeof(Action<Task>) })!;
        MethodInfo replacement = AccessTools.Method(typeof(Patches), nameof(ContinueInline));
        int n = 0;
        foreach (CodeInstruction i in instructions)
        {
            if (i.Calls(original)) { i.opcode = OpCodes.Call; i.operand = replacement; n++; }
            yield return i;
        }
        HookSites = n;
    }

    public static Task ContinueInline(Task task, Action<Task> action) => Board.Blind
        ? task.ContinueWith(action, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
        : task.ContinueWith(action);
}
