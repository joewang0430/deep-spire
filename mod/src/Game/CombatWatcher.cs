using System;
using System.Reflection;
using System.Threading;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Logging;
using DeepSpire.Core;

namespace DeepSpire.Game;

/// <summary>
/// Translates what happens in the game into the state machine's triggers.
/// Everything comes from the game's own signals, no polling: outside a combat no code of this class runs.
///
/// No hooks (Harmony) on purpose. A hook on a small game function is not reliable: when another mod that was loaded
/// before ours hooks the function calling it, the game runs a recompiled caller with the small function's code
/// copied into it, and the hook is never reached. That happened with CombatManager.Reset (called by
/// RunManager.CleanUp, which JmcModLib hooks): quitting to the main menu in mid-fight went unnoticed.
/// </summary>
public static class CombatWatcher
{
    /// <summary>The current round (starts at 1). Only meaningful in InCombat.</summary>
    public static int Round { get; private set; } = 1;

    public static event Action? RoundChanged;

    // CombatManager keeps the running combat in this private field; the object in it carries a cancellation token
    // that the game cancels when the combat goes away (CombatManager.Reset -> CancelCombat -> CombatTurnState.Cancel).
    private static readonly FieldInfo? TurnStateField =
        typeof(CombatManager).GetField("_turnState", BindingFlags.Instance | BindingFlags.NonPublic);

    private static int _combatNumber;   // counts the combats seen, so a late signal of an earlier combat is ignored

    public static void Start()
    {
        CombatManager combat = CombatManager.Instance;
        combat.CombatBegan += state => Safe(() =>
        {
            SetRound(state.RoundNumber);
            StateMachine.Fire(Trigger.CombatBegan);
            WatchForDrop();
        });
        combat.TurnStarted += state => Safe(() => SetRound(state.RoundNumber));
        combat.CombatEnded += _ => Safe(() => StateMachine.Fire(Trigger.CombatEnded));
    }

    /// <summary>
    /// Quitting to the main menu in mid-fight fires no CombatEnded; the game only cancels the combat.
    /// Leaving the room after a finished fight cancels it too; by then the state is Waiting and the state machine ignores it.
    /// </summary>
    private static void WatchForDrop()
    {
        int number = ++_combatNumber;
        object? turnState = TurnStateField?.GetValue(CombatManager.Instance);
        object? token = turnState?.GetType().GetProperty("Ct")?.GetValue(turnState);
        if (token is not CancellationToken cancelled)
        {
            Log.Error("DeepSpire: cannot watch this combat for being dropped (CombatManager._turnState / its Ct not found)");
            return;
        }
        cancelled.Register(() => Safe(() =>
        {
            if (number == _combatNumber) StateMachine.Fire(Trigger.CombatDropped);
        }));
    }

    private static void SetRound(int round)
    {
        if (round == Round) return;
        Round = round;
        RoundChanged?.Invoke();
    }

    /// <summary>This code is called from the game's combat logic: on an error only log it, never let the exception reach the game.</summary>
    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception e) { Log.Error($"DeepSpire: combat event handler failed: {e}"); }
    }

#if DEBUG
    internal static void DevSetRound(int round) => SetRound(round);
#endif
}
