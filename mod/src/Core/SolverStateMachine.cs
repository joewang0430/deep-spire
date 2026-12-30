using System;
using MegaCrit.Sts2.Core.Logging;

namespace DeepSpire.Core;

/// <summary>The states of the second, windowless copy of the game (the "solver"), as seen from the player's game.</summary>
public enum SolverState
{
    Held,        // not started: the computer has too little free memory for it. Looked at again when a fight begins.
    Loading,     // being started: the process is launching and the game in it is loading
    Ready,       // loaded and connected, and it holds no fight
    Syncing,     // it was given the player's position and is getting there
    Synced,      // it stands at the position that was last given to it
    OutOfSync,   // it could not get to the position; nothing more is given to it until this fight is over
    Failed,      // could not be started, did not become ready in time, or went away
}

/// <summary>The events that can change the solver state.</summary>
public enum SolverTrigger
{
    HeldBack,       // the solver was not started because the computer is short of memory
    Starting,       // the solver is being started after all
    BecameReady,    // the solver reported that it has finished loading
    PositionSent,   // the player's game handed it the current position
    Synced,         // the solver reported that it stands at that position
    SyncFailed,     // the solver reported that it could not get there
    FightClosed,    // the fight is over or was left, and the solver was told to drop it
    Lost,           // start failed / no report in time / the process or the connection is gone
}

/// <summary>
/// The second state machine. It is independent of StateMachine: that one says where the player is (waiting or in a
/// combat), this one says how the solver is doing. Any combination of the two can occur, e.g. the player is already
/// in a combat while the solver is still loading.
/// Only Fire changes the state; subscribers are told only when it really changed.
/// Transition table:
///   Loading                       --HeldBack-->      Held
///   Held                          --Starting-->      Loading
///   Loading                       --BecameReady-->   Ready
///   Ready / Syncing / Synced      --PositionSent-->  Syncing
///   Syncing                       --Synced-->        Synced
///   Syncing                       --SyncFailed-->    OutOfSync
///   Syncing / Synced / OutOfSync  --FightClosed-->   Ready
///   any state but Failed          --Lost-->          Failed
///   any other combination: ignored (Failed is final until the game is restarted)
/// </summary>
public static class SolverStateMachine
{
    public static SolverState State { get; private set; } = SolverState.Loading;

    /// <summary>Why the state is Failed, OutOfSync or Held (for the log; English). Empty in the other states.</summary>
    public static string FailureReason { get; private set; } = "";

    /// <summary>(from, to), called after the state has changed.</summary>
    public static event Action<SolverState, SolverState>? Changed;

    public static void Fire(SolverTrigger trigger, string reason = "")
    {
        SolverState? next = Next(State, trigger);
        if (next == null || next == State) return;

        SolverState from = State;
        State = next.Value;
        FailureReason = State is SolverState.Failed or SolverState.OutOfSync or SolverState.Held ? reason : "";
        Log.Info($"DeepSpire: solver state {from} -> {State} ({trigger}{(reason.Length > 0 ? ": " + reason : "")})");

        // One failing subscriber must not affect the others.
        if (Changed == null) return;
        foreach (Delegate handler in Changed.GetInvocationList())
        {
            try { ((Action<SolverState, SolverState>)handler)(from, State); }
            catch (Exception e) { Log.Error($"DeepSpire: solver state handler failed: {e}"); }
        }
    }

    private static SolverState? Next(SolverState state, SolverTrigger trigger) => (state, trigger) switch
    {
        (SolverState.Loading, SolverTrigger.HeldBack) => SolverState.Held,
        (SolverState.Held, SolverTrigger.Starting) => SolverState.Loading,
        (SolverState.Loading, SolverTrigger.BecameReady) => SolverState.Ready,
        (SolverState.Ready or SolverState.Syncing or SolverState.Synced, SolverTrigger.PositionSent) => SolverState.Syncing,
        (SolverState.Syncing, SolverTrigger.Synced) => SolverState.Synced,
        (SolverState.Syncing, SolverTrigger.SyncFailed) => SolverState.OutOfSync,
        (SolverState.Syncing or SolverState.Synced or SolverState.OutOfSync, SolverTrigger.FightClosed) => SolverState.Ready,
        (not SolverState.Failed, SolverTrigger.Lost) => SolverState.Failed,
        _ => null,
    };
}
