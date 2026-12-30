using System;
using MegaCrit.Sts2.Core.Logging;

namespace DeepSpire.Core;

/// <summary>The mod's two top-level states.</summary>
public enum ModState
{
    Waiting,    // not in a combat: nothing is computed, the UI only shows "waiting"
    InCombat,   // in a combat: the mod is working
}

/// <summary>The events that can change the state.</summary>
public enum Trigger
{
    CombatBegan,     // a combat has started
    CombatEnded,     // the combat was fought to the end (won or lost)
    CombatDropped,   // the combat went away unfinished (e.g. quitting to the main menu mid-fight)
}

/// <summary>
/// The state machine. Only Fire changes the state; subscribers are told only when it really changed.
/// Transition table:
///   Waiting  --CombatBegan-->                  InCombat
///   InCombat --CombatEnded / CombatDropped-->  Waiting
///   any other combination: ignored
/// </summary>
public static class StateMachine
{
    public static ModState State { get; private set; } = ModState.Waiting;

    /// <summary>(from, to), called after the state has changed.</summary>
    public static event Action<ModState, ModState>? Changed;

    public static void Fire(Trigger trigger)
    {
        ModState? next = Next(State, trigger);
        if (next == null) return;

        ModState from = State;
        State = next.Value;
        Log.Info($"DeepSpire: state {from} -> {State} ({trigger})");

        // One failing subscriber must not affect the others, and no exception may travel back into the game's combat code.
        if (Changed == null) return;
        foreach (Delegate handler in Changed.GetInvocationList())
        {
            try { ((Action<ModState, ModState>)handler)(from, State); }
            catch (Exception e) { Log.Error($"DeepSpire: state handler failed: {e}"); }
        }
    }

    private static ModState? Next(ModState state, Trigger trigger) => (state, trigger) switch
    {
        (ModState.Waiting, Trigger.CombatBegan) => ModState.InCombat,
        (ModState.InCombat, Trigger.CombatEnded) => ModState.Waiting,
        (ModState.InCombat, Trigger.CombatDropped) => ModState.Waiting,
        _ => null,
    };
}
