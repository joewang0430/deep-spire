using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace DeepSpire.Solver;

/// Which situation the position is in after a step.
///   Ready  the player is to act      Choice the game is waiting for a card choice (e.g. "choose a card to discard")
///   Won / Lost the combat is over    Stuck  none of these (this line cannot continue; only a restore helps)
public enum StepResult { Ready, Choice, Won, Lost, Stuck }

public enum MoveKind { PlayCard, UsePotion, EndTurn, Pick, Confirm }

/// One move: play a card (optionally with a target) / use a potion (optionally with a target) / end the turn /
/// pick one card in a choice / confirm the choice ("these are my picks").
public readonly struct Move
{
    public readonly MoveKind Kind;
    public readonly CardModel? Card;
    public readonly PotionModel? Potion;
    public readonly Creature? Target;
    public Move(MoveKind kind, CardModel? card = null, Creature? target = null) { Kind = kind; Card = card; Potion = null; Target = target; }
    public Move(PotionModel potion, Creature? target) { Kind = MoveKind.UsePotion; Card = null; Potion = potion; Target = target; }
    public bool IsEndTurn => Kind == MoveKind.EndTurn;
    /// True for what a player counts as one action (a card, a potion, end turn); false for the steps of a card choice.
    public bool IsAction => Kind is MoveKind.PlayCard or MoveKind.UsePotion or MoveKind.EndTurn;
    public override string ToString() => Kind switch
    {
        MoveKind.PlayCard => Card!.Id.Entry + (Target != null ? " -> " + Target.Name : ""),
        MoveKind.UsePotion => "potion " + Potion!.Id.Entry + (Target != null ? " -> " + Target.Name : ""),
        MoveKind.EndTurn => "END_TURN",
        MoveKind.Pick => "pick " + Card!.Id.Entry,
        _ => "confirm",
    };
}

/// One card choice the game is waiting on: pick Min to Max cards from Options.
public sealed class Choice
{
    public List<CardModel> Options = new();
    public List<CardModel> Picked = new();
    public int Min, Max;
    public TaskCompletionSource<IEnumerable<CardModel>> Done = new();
}

/// The board's own state. It is saved and restored together with the game state (it is one of the snapshot roots).
public sealed class BoardState
{
    public int Outcome;                 // 0 not over, 1 won, 2 lost (written by the patch in Patches)
    public string? Stuck;
    public List<Choice> Pending = new();
}

/// The "board" a search plays on: the combat of the game copy this code runs in. Moves are executed by the game's own
/// rules code and undone with Snapshot. In the GitHub edition that copy is the windowless second game, where the
/// player's fight was rebuilt from a recording.
/// During a search it is in "blind" mode: the rules run as usual but no screen node is touched.
public static class Board
{
    public static bool Blind;                 // a search is running (the patches use this to decide whether to step in)
    public static readonly BoardState S = new BoardState();

    public static long CallbacksRun, CallbackErrors, StepsDone;
    public static readonly List<string> Errors = new();

    private static GodotSynchronizationContext? _ctx;
    private static BlockingCollection<(SendOrPostCallback Callback, object State)>? _ctxQueue;

    /// The objects a snapshot starts from.
    public static void SetRoots()
    {
        Snapshot.Roots.Clear();
        Snapshot.Roots.Add(RunManager.Instance);
        Snapshot.Roots.Add(CombatManager.Instance);
        Snapshot.Roots.Add(NetCombatCardDb.Instance);
        Snapshot.Roots.Add(S);
    }

    // ---------- reading the position ----------

    public static CombatState? State => CombatManager.Instance.DebugOnlyGetState();
    public static Player? Me => LocalContext.GetMe(State);

    /// Whether the player can act now. Returns null if so, otherwise the reason.
    public static string? WhyNotReady()
    {
        RunManager run = RunManager.Instance;
        CombatManager cm = CombatManager.Instance;
        if (!run.IsInProgress) return "no run";
        // Replay = a fight rebuilt from a recording; EnterBlind switches it to single-player rules for the search
        if (run.NetService.Type != NetGameType.Singleplayer && run.NetService.Type != NetGameType.Replay) return "multiplayer";
        if (!cm.IsInProgress) return "not in combat";
        if (cm.IsOverOrEnding) return "combat ending";
        CombatState? s = State; Player? me = Me;
        if (s == null || me == null) return "no state";
        if (s.CurrentSide != CombatSide.Player) return "enemy side";
        PlayerCombatState? pcs = me.PlayerCombatState;
        if (pcs == null || pcs.Phase != PlayerTurnPhase.Play) return "phase " + pcs?.Phase;
        if (!me.Creature.IsAlive) return "dead";
        if (cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo) return "ending turn";
        if (cm.IsPlayerReadyToEndTurn(me)) return "turn already ended";
        if (cm.PlayerActionsDisabled) return "actions disabled";
        if (cm.IsPaused) return "combat paused";
        if (run.ActionExecutor.IsRunning) return "executor running";
        if (run.ActionExecutor.IsPaused) return "executor paused";
        if (run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase) return "sync " + run.ActionQueueSynchronizer.CombatState;
        if (!run.ActionQueueSet.IsEmpty) return "queue not empty";
        return null;
    }

    /// All moves available in the current position.
    /// Normally: every playable card in hand x every legal target, every usable potion x every legal target, plus "end turn" last.
    /// While the game waits for a card choice: every option not picked yet; plus "confirm" once the minimum number is picked.
    public static List<Move> ListMoves()
    {
        List<Move> moves = new();
        if (S.Pending.Count > 0)
        {
            Choice c = S.Pending[0];
            foreach (CardModel card in c.Options) if (!c.Picked.Contains(card)) moves.Add(new Move(MoveKind.Pick, card));
            if (c.Picked.Count >= c.Min) moves.Add(new Move(MoveKind.Confirm));
            return moves;
        }
        CombatState s = State!; Player me = Me!;
        foreach (CardModel card in me.PlayerCombatState!.Hand.Cards.ToList())
        {
            if (!card.CanPlay()) continue;
            if (card.TargetType == TargetType.AnyEnemy)
            {
                foreach (Creature e in s.HittableEnemies) if (card.IsValidTarget(e)) moves.Add(new Move(MoveKind.PlayCard, card, e));
            }
            else if (card.TargetType == TargetType.AnyAlly)
            {
                foreach (Creature a in s.PlayerCreatures) if (card.IsValidTarget(a)) moves.Add(new Move(MoveKind.PlayCard, card, a));
            }
            else if (card.IsValidTarget(null)) moves.Add(new Move(MoveKind.PlayCard, card));
        }
        AddPotionMoves(moves, s, me);
        moves.Add(new Move(MoveKind.EndTurn));
        return moves;
    }

    /// The potions the game would let the player use right now (the conditions of the game's own potion pop-up),
    /// each with every target the game would accept.
    private static void AddPotionMoves(List<Move> moves, CombatState s, Player me)
    {
        if (!me.CanUseOrRemovePotions || RunManager.Instance.IsPotionUseLocked) return;
        foreach (PotionModel? potion in me.PotionSlots)
        {
            if (potion == null || potion.IsQueued || !potion.PassesCustomUsabilityCheck) continue;
            if (potion.Usage != PotionUsage.CombatOnly && potion.Usage != PotionUsage.AnyTime) continue;
            switch (potion.TargetType)
            {
                case TargetType.AnyEnemy:
                    foreach (Creature e in s.HittableEnemies) if (potion.IsValidTarget(e)) moves.Add(new Move(potion, e));
                    break;
                case TargetType.AnyPlayer:
                case TargetType.AnyAlly:
                    foreach (Creature a in s.PlayerCreatures) if (potion.IsValidTarget(a)) moves.Add(new Move(potion, a));
                    break;
                default:
                    // no target to choose: the game itself fills in the owner where the potion wants one
                    moves.Add(new Move(potion, null));
                    break;
            }
        }
    }

    /// The game's own checksum of the current combat state (cards in every pile, creatures, powers, random-number
    /// state, ...): the number its multiplayer uses to detect that two machines disagree. Two positions with the
    /// same checksum are the same position.
    public static uint Hash()
    {
        RunState state = RunManager.Instance.DebugOnlyGetState()!;
        // a checksum tracker of our own, outside the saved objects: hashing with the run's tracker would change its
        // write buffer, and every restore would then have to write that buffer back
        _hasher ??= new ChecksumTracker(new NetSingleplayerGameService(), state);
        return _hasher.GenerateChecksum(NetFullCombatState.FromRun(state, null));
    }

    private static ChecksumTracker? _hasher;

    public static string Summary()
    {
        CombatState? s = State; Player? me = Me;
        if (s == null || me == null) return "(no combat)";
        PlayerCombatState pcs = me.PlayerCombatState!;
        string enemies = string.Join(", ", s.Enemies.Select(e => $"{e.Name} {e.CurrentHp}hp/{e.Block}b"));
        string hand = string.Join(",", pcs.Hand.Cards.Select(c => c.Id.Entry));
        return $"round {s.RoundNumber} turn {pcs.TurnNumber} | me {me.Creature.CurrentHp}hp/{me.Creature.Block}b energy {pcs.Energy} | hand[{pcs.Hand.Cards.Count}] {hand} | draw {pcs.DrawPile.Cards.Count} discard {pcs.DiscardPile.Cards.Count} | {enemies}";
    }

    // ---------- making a step ----------

    /// Executes one move in blind mode and runs until the next point where the player must decide (a play or a card choice), or the combat ends.
    public static StepResult Step(Move m)
    {
        if (!Blind) throw new InvalidOperationException("Step outside blind mode");
        StepsDone++;
        switch (m.Kind)
        {
            case MoveKind.PlayCard:
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(m.Card!, m.Target));
                break;
            case MoveKind.UsePotion:
                m.Potion!.EnqueueManualUse(m.Target);   // the game's own "use this potion" entry point
                break;
            case MoveKind.EndTurn:
                Player me = Me!;
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, me.PlayerCombatState!.TurnNumber));
                break;
            case MoveKind.Pick:
            {
                Choice c = S.Pending[0];
                c.Picked.Add(m.Card!);
                if (c.Picked.Count >= c.Max || c.Picked.Count == c.Options.Count) Answer(c);
                break;
            }
            case MoveKind.Confirm:
                Answer(S.Pending[0]);
                break;
        }
        if (!Drain(200000)) { S.Stuck = "continuation queue never became empty"; return StepResult.Stuck; }
        if (S.Outcome == 1) return StepResult.Won;
        if (S.Outcome == 2) return StepResult.Lost;
        if (S.Stuck != null) return StepResult.Stuck;
        if (S.Pending.Count > 0) return StepResult.Choice;
        string? why = WhyNotReady();
        if (why == null) return StepResult.Ready;
        S.Stuck = why;
        return StepResult.Stuck;
    }

    private static void Answer(Choice c)
    {
        S.Pending.RemoveAt(0);
        c.Done.SetResult(c.Picked);    // the game code waiting for this choice continues from here
    }

    /// The game asks this object when it needs the player to choose cards. It does not answer on the spot: it records the question in S.Pending and waits for the search to pick.
    private sealed class Selector : ICardSelector
    {
        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            List<CardModel> list = options.ToList();
            if (list.Count == 0 || maxSelect <= 0) return Task.FromResult<IEnumerable<CardModel>>(new List<CardModel>());
            if (list.Count <= minSelect) return Task.FromResult<IEnumerable<CardModel>>(list);     // nothing to choose
            Choice c = new Choice { Options = list, Min = Math.Max(0, minSelect), Max = Math.Min(maxSelect, list.Count) };
            S.Pending.Add(c);
            return c.Done.Task;
        }

        public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives)
        {
            S.Stuck ??= "card reward asked during search";
            throw new NotSupportedException("card rewards are not part of a combat search");
        }
    }

    // ---------- pending queue ----------
    // The code that "continues after an await" in the game is put into a Godot queue, normally emptied once per frame.
    // A search cannot wait for the next frame, so we run the queue empty ourselves.

    private static bool GrabContext()
    {
        if (_ctx != null) return true;
        if (SynchronizationContext.Current is not GodotSynchronizationContext g) return false;
        _ctx = g;
        _ctxQueue = typeof(GodotSynchronizationContext).GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(g)
            as BlockingCollection<(SendOrPostCallback Callback, object State)>;
        return true;
    }

    public static bool HasContext => GrabContext();
    public static bool HasQueueAccess => GrabContext() && _ctxQueue != null;
    public static int Pending => _ctxQueue?.Count ?? -1;

    /// Runs the queue empty. Returns false if it is still not empty after cap items (guards against an endless loop freezing the game).
    public static bool Drain(int cap)
    {
        if (!GrabContext()) throw new InvalidOperationException("no Godot synchronization context on this thread");
        if (_ctxQueue == null) { _ctx!.ExecutePendingContinuations(); return true; }
        int n = 0;
        while (_ctxQueue.TryTake(out (SendOrPostCallback Callback, object State) item))
        {
            if (++n > cap) { _ctxQueue.Add(item); return false; }
            CallbacksRun++;
            try { item.Callback(item.State); }
            catch (Exception e) { CallbackErrors++; NoteError("callback: " + e); }
        }
        return true;
    }

    /// Throws away whatever is left in the queue (only used when a simulation cannot finish normally; a restore follows immediately).
    public static int DiscardPending()
    {
        if (_ctxQueue == null) return 0;
        int n = 0;
        while (_ctxQueue.TryTake(out _)) n++;
        return n;
    }

    public static void NoteError(string s)
    {
        if (Errors.Count < 12) Errors.Add(s.Length > 1500 ? s[..1500] : s);
    }

    // ---------- blind mode ----------

    private static FieldInfo[]? _singletons;
    private static object?[]? _singletonValues;
    private static bool _oldTestMode, _oldChecksums, _oldRecording;
    private static LogLevel _oldLogLevel;
    private static readonly List<KeyValuePair<LogType, LogLevel>> OldLogLevels = new();
    private static readonly Selector TheSelector = new Selector();
    private static readonly FieldInfo? LocalSelectorField = typeof(MegaCrit.Sts2.Core.CardSelection.CardSelectorStack)
        .GetField("_localSelector", BindingFlags.Instance | BindingFlags.NonPublic);

    private static FieldInfo[] FindSingletons()
    {
        // Almost every screen entry point used by rules code starts from NGame.Instance; three others have static fields of their own.
        (string type, string field)[] wanted =
        {
            ("MegaCrit.Sts2.Core.Nodes.NGame", "<Instance>k__BackingField"),
            ("MegaCrit.Sts2.Core.Nodes.CommonUi.NModalContainer", "<Instance>k__BackingField"),
            ("MegaCrit.Sts2.Core.Nodes.Screens.Bestiary.NBestiary", "<Instance>k__BackingField"),
            ("MegaCrit.Sts2.Core.Audio.Debug.NDebugAudioManager", "_instance"),
        };
        Assembly game = typeof(CombatManager).Assembly;
        List<FieldInfo> found = new();
        foreach ((string type, string field) in wanted)
        {
            FieldInfo? f = game.GetType(type)?.GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (f == null) throw new InvalidOperationException("screen singleton not found: " + type + "." + field);
            found.Add(f);
        }
        return found.ToArray();
    }

    /// Checks before starting a search: without these it cannot start. Returns null if it can.
    public static string? WhyCannotSearch()
    {
        if (LocalSelectorField == null) return "CardSelectorStack._localSelector not found";
        string? why = WhyNotReady();
        if (why != null) return why;
        if (RunManager.Instance.CardSelectorStack?.LocalSelector != null) return "another card selector is active";
        if (State!.Players.Count != 1) return "not a single-player fight";
        return null;
    }

    public static int NetRefsSwapped, NetRefsSkipped;   // from the last EnterBlind, for reports

    /// Enters blind mode. Must be called after the "first snapshot" is saved: of the things changed here, those that are game state are undone by restoring that snapshot.
    /// swapNetService: false when re-entering for a fight whose snapshots were taken in blind mode. The first restore of
    /// such a snapshot brings the swapped references back, so the walk through all objects is not needed again.
    public static void EnterBlind(bool swapNetService = true)
    {
        if (Blind) throw new InvalidOperationException("already blind");
        _singletons ??= FindSingletons();
        _singletonValues = new object?[_singletons.Length];
        _oldTestMode = TestMode.IsOn;
        _oldLogLevel = MegaCrit.Sts2.Core.Logging.Logger.GlobalLogLevel;
        for (int k = 0; k < _singletons.Length; k++) _singletonValues[k] = _singletons[k].GetValue(null);
        // global state is changed from here on; LeaveBlind must be called (callers use try/finally)
        Blind = true;
        TestMode.IsOn = true;
        // The game logs every card played. Its logger has a level per kind of message that goes before the global
        // one, so both are raised: during a search only errors are written.
        MegaCrit.Sts2.Core.Logging.Logger.GlobalLogLevel = LogLevel.Error;
        OldLogLevels.Clear();
        OldLogLevels.AddRange(MegaCrit.Sts2.Core.Logging.Logger.logLevelTypeMap);
        foreach (KeyValuePair<LogType, LogLevel> entry in OldLogLevels) MegaCrit.Sts2.Core.Logging.Logger.logLevelTypeMap[entry.Key] = LogLevel.Error;
        for (int k = 0; k < _singletons.Length; k++) _singletons[k].SetValue(null, null);
        RunManager run = RunManager.Instance;
        LocalSelectorField!.SetValue(run.CardSelectorStack, TheSelector);   // card choices now ask us instead of opening a screen

        // The game's bookkeeping for multiplayer and for its own fight recording: not rules, and not saved by Snapshot.
        _oldChecksums = run.ChecksumTracker.IsEnabled; _oldRecording = run.CombatReplayWriter.IsEnabled;
        run.ChecksumTracker.IsEnabled = false;
        run.CombatReplayWriter.IsEnabled = false;

        // A fight rebuilt from a recording runs in the game's "replay" mode: there the game does not act on a requested
        // move and takes card choices only from the recording. For the search, every rules object is pointed at a
        // service that answers "single-player" instead. Restoring the first snapshot points them back.
        NetRefsSwapped = 0; NetRefsSkipped = 0;
        if (swapNetService && run.NetService.Type == NetGameType.Replay)
            NetRefsSwapped = Snapshot.ReplaceReference(run.NetService, new SearchNetService(run.NetService), out NetRefsSkipped);
    }

    /// Leaves blind mode. Call after restoring the "first snapshot".
    public static void LeaveBlind()
    {
        if (!Blind) return;
        if (ReferenceEquals(RunManager.Instance.CardSelectorStack?.LocalSelector, TheSelector))
            LocalSelectorField!.SetValue(RunManager.Instance.CardSelectorStack, null);
        RunManager.Instance.ChecksumTracker.IsEnabled = _oldChecksums;
        RunManager.Instance.CombatReplayWriter.IsEnabled = _oldRecording;
        for (int k = 0; k < _singletons!.Length; k++) _singletons[k].SetValue(null, _singletonValues![k]);
        MegaCrit.Sts2.Core.Logging.Logger.GlobalLogLevel = _oldLogLevel;
        foreach (KeyValuePair<LogType, LogLevel> entry in OldLogLevels) MegaCrit.Sts2.Core.Logging.Logger.logLevelTypeMap[entry.Key] = entry.Value;
        TestMode.IsOn = _oldTestMode;
        Blind = false;
    }
}
