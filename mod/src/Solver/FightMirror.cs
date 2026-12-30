using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Debug.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace DeepSpire.Solver;

/// <summary>
/// Makes the game this code runs in stand at the position of a fight that is played somewhere else, from the
/// game's own recording of that fight (the run as it was when the room was entered + every input since).
///
/// Sync(recording) is called again and again with a longer and longer recording of the same fight. The first call
/// loads the fight with the game's own replay set-up and hands the game the recorded inputs; a later call hands
/// over only the inputs that are new. A recording that does not continue the loaded fight (another fight, or the
/// same fight started over) makes it drop what is loaded and start from the beginning.
///
/// The result is checked with the game's own checksums: the recording holds a checksum of the whole combat state
/// after every action and at every turn start, and this game produces its own at the same moments. A sync counts
/// only if every checksum of the recording was produced here with the same value.
/// </summary>
internal static class FightMirror
{
    public sealed class Result
    {
        public bool Ok;
        public string Error = "";
        public bool Rebuilt;             // the fight was loaded from the beginning in this call
        public int InputsFed;            // inputs handed to the game in this call
        public int InputsTotal;          // inputs in the recording
        public int PlayerActionsFed;     // of the inputs handed over in this call: cards, potions and end-turns
        public int ChoicesFed;           // of the inputs handed over in this call: answers to card choices
        public int ChecksumsTotal;       // checksums in the recording
        public int ChecksumsMatched;     // of those, produced here with the same value (all calls of this fight together)
        public double Seconds;
    }

    private static SceneTree _tree = null!;
    private static bool _hooked;
    private static bool _busy;
    private static readonly PacketWriter Writer = new();
    private static readonly MethodInfo? RunReplayMethod = AccessTools.Method(typeof(NMultiplayerTest), "RunReplay");

    private static byte[]? _start;                               // the loaded fight's recording without inputs and checksums: tells fights apart
    private static readonly List<byte[]> Fed = new();            // every input already handed to the game, in its serialized form
    private static readonly Dictionary<uint, uint> Expected = new();          // checksum id -> value according to the recording
    private static readonly Dictionary<uint, string> ExpectedContext = new();
    private static readonly Dictionary<uint, (uint Value, string Context)> Produced = new();   // checksum id -> value produced here
    private static readonly HashSet<uint> Seen = new();          // ids that are in both and were compared
    private static ChecksumTracker? _tracker;                    // the loaded run's checksum producer

    // counters of the loaded fight
    public static int Matched, Mismatched;
    public static string FirstMismatch = "";
    public static int Generated => Produced.Count;
    public static int NotInRecording => Produced.Count - Seen.Count;   // produced here, not (or not yet) in the recording
    public static int ExpectedCount => Expected.Count;
    public static int SeenCount => Seen.Count;

    /// <summary>True while a fight is loaded.</summary>
    public static bool Loaded => _start != null;

    /// <summary>Called when a fight has just been loaded from its beginning, before any input is handed over.</summary>
    public static Action? AfterSetUp;

#if DEBUG
    /// <summary>
    /// For the developer tools: called before each recorded card / potion / end-turn is handed over, at the moment
    /// the game is ready for it (the position a player would be looking at).
    /// </summary>
    public static Func<GameAction, Task>? BeforePlayerAction;
#endif

    public static void Init(SceneTree tree)
    {
        _tree = tree;
        if (_hooked) return;
        _hooked = true;
        // The game's replay set-up creates the run's checksum producer and gives it the recording's checksums just
        // before the fight is loaded. Listening from that moment on means no checksum is missed.
        new Harmony("DeepSpire.FightMirror").Patch(
            AccessTools.Method(typeof(ChecksumTracker), nameof(ChecksumTracker.LoadReplayChecksums)),
            postfix: new HarmonyMethod(typeof(FightMirror), nameof(AfterChecksumsLoaded)));
    }

    /// <summary>
    /// Brings this game to the end of the recording. Never throws: a failure is reported in the result, and the
    /// fight is dropped then (the game is back at the main menu).
    /// </summary>
    public static async Task<Result> Sync(byte[] recording, double timeoutSeconds)
    {
        Result r = new();
        if (_busy) { r.Error = "a sync is already running"; return r; }
        _busy = true;
        Stopwatch clock = Stopwatch.StartNew();
        Deadline deadline = new(clock, timeoutSeconds);
        try
        {
            if (RunReplayMethod == null) throw new MissingMethodException("NMultiplayerTest.RunReplay");
            PacketReader reader = new();
            reader.Reset(recording);
            CombatReplay replay = reader.Read<CombatReplay>();
            byte[] start = StartKey(replay);
            List<byte[]> keys = new(replay.events.Count);
            foreach (CombatReplayEvent e in replay.events) keys.Add(Serialized(e));
            r.InputsTotal = keys.Count;
            r.ChecksumsTotal = replay.checksumData.Count;

            if (Continues(start, keys))
            {
                // The game's own replay check looks checksums up in the list it was given: give it the longer one.
                // Our hook on this call adds the new entries to Expected.
                _tracker!.LoadReplayChecksums(replay.checksumData, _tracker.NextId);
            }
            else
            {
                r.Rebuilt = true;
                await CloseLoaded();
                await SetUp(replay, start);
            }
            r.InputsFed = await Feed(replay.events, keys, deadline, r);
            await Settle(deadline);
            if (Mismatched > 0) throw new InvalidOperationException("checksum differs from the recording: " + FirstMismatch);
            r.Ok = true;
        }
        catch (Exception e)
        {
            r.Error = e is TimeoutException ? e.Message : e.ToString();
            try { await CloseLoaded(); }
            catch (Exception e2) { Log.Error($"DeepSpire: could not drop the fight after a failed sync: {e2}"); }
        }
        finally
        {
            _busy = false;
        }
        r.ChecksumsMatched = Matched;
        r.Seconds = clock.Elapsed.TotalSeconds;
        return r;
    }

    /// <summary>Drops the loaded fight: the game goes back to its main menu. Does nothing if no run is loaded.</summary>
    public static async Task Close()
    {
        if (_busy) throw new InvalidOperationException("a sync is running");
        _busy = true;
        try { await CloseLoaded(); }
        finally { _busy = false; }
    }

    private static async Task CloseLoaded()
    {
        _start = null;
        _tracker = null;
        Fed.Clear();
        if (!RunManager.Instance.IsInProgress) return;
        await NGame.Instance!.ReturnToMainMenu();   // the game's own way out of a run
        ReleaseCardDb();
    }

    private static readonly MethodInfo? CardDbCombatEnded = AccessTools.Method(typeof(NetCombatCardDb), "OnCombatEnded");
    private static readonly FieldInfo? CardDbSubscriptions = AccessTools.Field(typeof(NetCombatCardDb), "_subscriptions");

    /// <summary>
    /// The game's card database subscribes to every card pile at the start of a fight and lets go of them only
    /// when the fight is fought to its end. A fight that is left unfinished stays attached to it, with everything
    /// that belongs to that fight; every stored position would then contain all earlier fights as well.
    /// This runs the game's own "fight ended" clean-up of the database for the fight that was just left.
    /// </summary>
    private static void ReleaseCardDb()
    {
        try
        {
            int held = (CardDbSubscriptions?.GetValue(NetCombatCardDb.Instance) as System.Collections.ICollection)?.Count ?? -1;
            if (held == 0) return;
            if (CardDbCombatEnded == null) { Log.Error("DeepSpire: NetCombatCardDb.OnCombatEnded not found: card piles of left fights stay attached"); return; }
            CardDbCombatEnded.Invoke(NetCombatCardDb.Instance, new object?[] { null });
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire: releasing the card piles of the left fight failed: {e}");
        }
    }

    /// <summary>Whether the recording is the loaded fight plus more inputs.</summary>
    private static bool Continues(byte[] start, List<byte[]> keys)
    {
        if (_start == null || _tracker == null) return false;
        if (!RunManager.Instance.IsInProgress || !CombatManager.Instance.IsInProgress) return false;
        if (!start.AsSpan().SequenceEqual(_start) || keys.Count < Fed.Count) return false;
        for (int i = 0; i < Fed.Count; i++)
            if (!keys[i].AsSpan().SequenceEqual(Fed[i])) return false;
        return true;
    }

    /// <summary>Loads the fight as it was when its room was entered. No input is handed over here.</summary>
    private static async Task SetUp(CombatReplay replay, byte[] start)
    {
        Expected.Clear(); ExpectedContext.Clear(); Produced.Clear(); Seen.Clear();
        Matched = Mismatched = 0;
        FirstMismatch = "";

        // The game's own playback function rebuilds the run from the recording and loads the room. It gets an empty
        // input list, because its own loop hands inputs over without waiting for the player's turn to be ready
        // (an end-turn with no card played before it gets lost); Feed below does the handing over.
        List<CombatReplayEvent> events = replay.events;
        replay.events = new List<CombatReplayEvent>();
        try { await (Task)RunReplayMethod!.Invoke(null, new object[] { replay, _tree, 0 })!; }
        finally { replay.events = events; }
        if (_tracker == null) throw new InvalidOperationException("the game's replay set-up did not load the recording's checksums");
        _start = start;
        try { AfterSetUp?.Invoke(); }
        catch (Exception e) { Log.Error($"DeepSpire: the after-set-up handler failed: {e}"); }
    }

    /// <summary>Hands the inputs that are new to the game in order, each one only when the game is ready for it.</summary>
    private static async Task<int> Feed(List<CombatReplayEvent> events, List<byte[]> keys, Deadline deadline, Result r)
    {
        RunManager run = RunManager.Instance;
        RunState state = run.DebugOnlyGetState() ?? throw new InvalidOperationException("no run is loaded");
        CombatManager combat = CombatManager.Instance;
        int fed = 0;
        for (int i = Fed.Count; i < events.Count; i++)
        {
            CombatReplayEvent e = events[i];
            switch (e.eventType)
            {
                case CombatReplayEventType.GameAction:
                {
                    GameAction action = e.action!.ToGameAction(state.GetPlayer(e.playerId!.Value)!);
                    while (combat.EndingPlayerTurnPhaseOne || combat.EndingPlayerTurnPhaseTwo) await NextFrame(deadline);
                    if (action.ActionType == GameActionType.CombatPlayPhaseOnly)
                    {
                        // a card, a potion or end-turn: the player's turn must be fully set up and everything before it finished
                        while (run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase
                               || run.ActionExecutor.IsRunning || !run.ActionQueueSet.IsEmpty) await NextFrame(deadline);
#if DEBUG
                        if (BeforePlayerAction != null) await BeforePlayerAction(action);
#endif
                        r.PlayerActionsFed++;
                    }
                    run.ActionQueueSet.EnqueueWithoutSynchronizing(action);
                    if (action is EndPlayerTurnAction || action is ReadyToBeginEnemyTurnAction) await run.ActionExecutor.FinishedExecutingActions();
                    break;
                }
                case CombatReplayEventType.HookAction:
                    run.ActionQueueSet.EnqueueWithoutSynchronizing(
                        run.ActionQueueSynchronizer.GetHookActionForId(e.hookId!.Value, e.playerId!.Value, e.gameActionType!.Value));
                    break;
                case CombatReplayEventType.ResumeAction:
                    run.ActionQueueSet.ResumeActionWithoutSynchronizing(e.actionId!.Value);
                    break;
                case CombatReplayEventType.PlayerChoice:
                    run.PlayerChoiceSynchronizer.ReceiveReplayChoice(state.GetPlayer(e.playerId!.Value)!, e.choiceId!.Value, e.playerChoiceResult!.Value);
                    r.ChoicesFed++;
                    break;
            }
            Fed.Add(keys[i]);
            fed++;
        }
        return fed;
    }

    /// <summary>
    /// After the last input the game may still be resolving it (enemy turn, next turn start). Waits until the game
    /// has come to rest and has produced every checksum of the recording, or one of them differs.
    /// </summary>
    private static async Task Settle(Deadline deadline)
    {
        while (Mismatched == 0)
        {
            bool atRest = !CombatManager.Instance.IsInProgress || Board.WhyNotReady() == null;
            if (atRest && Seen.Count >= Expected.Count) return;
            await NextFrame(deadline);
        }
    }

    // ---------- checksums ----------

    private static void AfterChecksumsLoaded(ChecksumTracker __instance, List<ReplayChecksumData> replayChecksums)
    {
        try
        {
            if (!_busy) return;
            foreach (ReplayChecksumData c in replayChecksums)
            {
                if (Expected.ContainsKey(c.checksumData.id)) continue;
                // the value is computed from the recorded state, the same way the game's own replay check does it
                Expected[c.checksumData.id] = __instance.GenerateChecksum(c.fullState);
                ExpectedContext[c.checksumData.id] = c.context;
                if (Produced.ContainsKey(c.checksumData.id)) Compare(c.checksumData.id);
            }
            if (ReferenceEquals(_tracker, __instance)) return;
            _tracker = __instance;
            __instance.ChecksumGenerated += OnChecksum;
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire: reading the recording's checksums failed: {e}");
        }
    }

    private static void OnChecksum(NetChecksumData data, string context, NetFullCombatState state)
    {
        Produced[data.id] = (data.checksum, context);
        if (Expected.ContainsKey(data.id)) Compare(data.id);
    }

    /// <summary>
    /// Compares one checksum that is now known from both sides. Usually the recording's value is known first; it is
    /// the other way round when a recording was taken a moment before the game produced the checksum of that position.
    /// </summary>
    private static void Compare(uint id)
    {
        if (!Seen.Add(id)) return;
        (uint value, string context) = Produced[id];
        uint want = Expected[id];
        if (want == value) { Matched++; return; }
        Mismatched++;
        if (FirstMismatch.Length == 0)
            FirstMismatch = $"id {id}, here '{context}' {value}, recording '{ExpectedContext[id]}' {want}";
    }

    // ---------- helpers ----------

    /// <summary>The recording without its inputs and checksums, serialized: equal for two recordings of the same fight.</summary>
    private static byte[] StartKey(CombatReplay replay)
    {
        CombatReplay start = new()
        {
            version = replay.version,
            gitCommit = replay.gitCommit,
            modelIdHash = replay.modelIdHash,
            choiceIds = replay.choiceIds,
            rewardIds = replay.rewardIds,
            nextActionId = replay.nextActionId,
            nextChecksumId = replay.nextChecksumId,
            nextHookId = replay.nextHookId,
            serializableRun = replay.serializableRun,
        };
        return Serialized(start);
    }

    private static byte[] Serialized<T>(T value) where T : IPacketSerializable
    {
        Writer.Reset();
        Writer.Write(value);
        Writer.ZeroByteRemainder();   // the unused bits of the last byte would otherwise hold leftovers of an earlier write
        return Writer.Buffer.AsSpan(0, Writer.BytePosition).ToArray();
    }

    private sealed class Deadline
    {
        private readonly Stopwatch _clock;
        private readonly double _seconds;
        public Deadline(Stopwatch clock, double seconds) { _clock = clock; _seconds = seconds; }
        public bool Passed => _clock.Elapsed.TotalSeconds > _seconds;
        public double Seconds => _seconds;
    }

    private static async Task NextFrame(Deadline deadline)
    {
        if (deadline.Passed)
        {
            throw new TimeoutException($"not at the position after {deadline.Seconds:F0} s: game state '{Board.WhyNotReady() ?? "ready"}', " +
                                       $"inputs handed over {Fed.Count}, checksums seen {Seen.Count}/{Expected.Count}");
        }
        await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
    }
}
