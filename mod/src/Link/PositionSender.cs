using System;
using System.Diagnostics;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using DeepSpire.Core;
using DeepSpire.Game;
using DeepSpire.Solver;

namespace DeepSpire.Link;

/// <summary>
/// The player's side: hands the fight in progress to the solver, and tells it when the fight is over.
///
/// When: every time the player can act and something has happened since the last hand-over, i.e. at the start of
/// each of the player's turns and after each card or potion has been resolved.
/// What: the game's own recording of the fight so far (PositionExport). The solver goes on from where it already
/// stands, so only the first hand-over of a fight costs it a full load.
///
/// The game produces a checksum at exactly the moments that matter here (after every action, at every turn start);
/// that is the wake-up signal. From then on this class looks once per frame whether the player can act, hands the
/// position over when that is so, and stops looking. Outside a combat, and in a combat while nothing happens, no
/// code of this class runs.
/// </summary>
internal static class PositionSender
{
    private static SceneTree _tree = null!;
    private static bool _looking;                 // the per-frame look is on
    private static bool _fightGiven;              // the solver holds (or is loading) the current fight
    private static int _number;                   // number of the last position handed over
    private static int _sentInputs = -1, _sentChecksums = -1;   // how far the recording was at the last hand-over
    private static ChecksumTracker? _tracker;     // the checksum producer we are subscribed to (the game makes a new one per run)

    public static void Start(SceneTree tree)
    {
        _tree = tree;
        StateMachine.Changed += OnModState;
        SolverStateMachine.Changed += OnSolverState;
    }

    private static void OnModState(ModState from, ModState to)
    {
        if (to == ModState.InCombat)
        {
            _sentInputs = _sentChecksums = -1;
            ChecksumTracker tracker = RunManager.Instance.ChecksumTracker;
            if (!ReferenceEquals(tracker, _tracker))
            {
                _tracker = tracker;
                tracker.ChecksumGenerated += (_, _, _) => StartLooking();
            }
            StartLooking();
        }
        else
        {
            StopLooking();
            SearchResult.Set(null);
            if (!_fightGiven) return;
            _fightGiven = false;
            SolverLauncher.Send(LinkProtocol.FightOver);
            SolverStateMachine.Fire(SolverTrigger.FightClosed);
        }
    }

    private static void OnSolverState(SolverState from, SolverState to)
    {
        if (to == SolverState.Ready && from == SolverState.Loading) StartLooking();   // the fight may have begun before the solver was there
        if (to == SolverState.Failed) { StopLooking(); _fightGiven = false; SearchResult.Set(null); }
    }

    /// <summary>Called from inside the game's combat code: it only switches the per-frame look on.</summary>
    private static void StartLooking()
    {
        if (_looking || StateMachine.State != ModState.InCombat || !SolverAccepts) return;
        _looking = true;
        _tree.ProcessFrame += Look;
    }

    private static void StopLooking()
    {
        if (!_looking) return;
        _looking = false;
        _tree.ProcessFrame -= Look;
    }

    private static bool SolverAccepts =>
        SolverStateMachine.State is SolverState.Ready or SolverState.Syncing or SolverState.Synced;

    private static void Look()
    {
        try
        {
            if (StateMachine.State != ModState.InCombat || !SolverAccepts) { StopLooking(); return; }
            string? why = Board.WhyNotReady();
            if (why == "multiplayer" || Board.State is { Players.Count: > 1 }) { StopLooking(); return; }   // not for this fight at all
            if (why != null) return;   // the game is busy (an action is running, the enemies are moving, a choice is open): look again next frame

            StopLooking();
            if (!PositionExport.TryGetProgress(out int inputs, out int checksums)) return;
            if (inputs == _sentInputs && checksums == _sentChecksums) return;   // nothing happened since the last hand-over

            Stopwatch clock = Stopwatch.StartNew();
            byte[]? recording = PositionExport.TryGetBytes();
            if (recording == null) return;
            string text = Convert.ToBase64String(recording);
#if DEBUG
            if (++DevHandOvers == DevCorruptHandOver) text = text[..(text.Length / 2)];
            DevLastBytes = recording.Length;
            DevLastExportMs = clock.Elapsed.TotalMilliseconds;
            DevLastSentAt = Stopwatch.GetTimestamp();
#endif
            _number++;
            _sentInputs = inputs;
            _sentChecksums = checksums;
            _fightGiven = true;
            SearchResult.Set(null);   // what was found belongs to the position before this one
            SolverLauncher.Send($"{LinkProtocol.Position} {_number} {text}");
            Log.Info($"DeepSpire: position {_number} handed to the solver: {inputs} inputs, {checksums} checksums, {recording.Length} bytes, {clock.Elapsed.TotalMilliseconds:F1} ms");
            SolverStateMachine.Fire(SolverTrigger.PositionSent);
        }
        catch (Exception e)
        {
            StopLooking();
            Log.Error($"DeepSpire: handing the position to the solver failed: {e}");
        }
    }

    /// <summary>A message from the solver (called by SolverLauncher).</summary>
    public static void OnMessage(string line)
    {
        string[] parts = line.Split(' ', 3);
        if (parts.Length < 2 || !int.TryParse(parts[1], out int number)) { Log.Error($"DeepSpire: unknown message from the solver: '{line}'"); return; }
        string rest = parts.Length > 2 ? parts[2] : "";
        switch (parts[0])
        {
            case LinkProtocol.Synced:
                Log.Info($"DeepSpire: solver synced position {number}: {rest}");
                if (number != _number) return;   // an answer about an older position: a newer one is already on its way
#if DEBUG
                DevLastSyncMs = Stopwatch.GetElapsedTime(DevLastSentAt).TotalMilliseconds;
                DevLastInfo = rest;
#endif
                SolverStateMachine.Fire(SolverTrigger.Synced);
                break;
            case LinkProtocol.SyncFailed:
                Log.Error($"DeepSpire: solver could not sync position {number}: {rest}");
                if (number != _number) return;
                SolverStateMachine.Fire(SolverTrigger.SyncFailed, rest);
                break;
            case LinkProtocol.Result:
                if (number != _number || StateMachine.State != ModState.InCombat) return;   // about a position the player has already left
                SearchResult.Set(SearchResult.Decode(rest));
                break;
            default:
                Log.Error($"DeepSpire: unknown message from the solver: '{line}'");
                break;
        }
    }

#if DEBUG
    // for the developer tools
    internal static int DevNumber => _number;
    internal static int DevHandOvers;
    internal static int DevCorruptHandOver = -1;   // this hand-over (counted from 1) is sent cut in half, to see a failed sync
    internal static int DevLastBytes;
    internal static double DevLastExportMs, DevLastSyncMs;
    internal static long DevLastSentAt;
    internal static string DevLastInfo = "";

    /// <summary>True if the position the game is in right now is the one last handed over.</summary>
    internal static bool DevUpToDate =>
        PositionExport.TryGetProgress(out int inputs, out int checksums) && inputs == _sentInputs && checksums == _sentChecksums;
#endif
}
