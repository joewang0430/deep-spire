#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using DeepSpire.Solver;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace DeepSpire.Dev;

/// <summary>
/// Developer tool. Exists only in Debug builds.
/// Purpose: check that the search machinery (play a move with the game's rules, save a position, go back to a saved
/// position) works inside the windowless game copy, on a fight rebuilt from a recording, and measure what one tree
/// node costs there. Called by DevReplayCheck at the start of a player turn, in the middle of the playback.
/// Two parts, each given half of the time budget:
///   playouts     random games from the current position to the end of the fight, going back to the start each time
///   tree pattern what a tree search does per node: go to a random saved position, play one move, save the result
/// Positions are compared with the game's own state checksum (the one its multiplayer uses to detect divergence).
/// </summary>
internal static class DevSearchCheck
{
    private const int MaxNodes = 300;           // saved positions kept at once in the tree-pattern part

    private sealed class Node
    {
        public Snapshot.Snap Snap = null!;
        public uint Hash;
        public bool IsChoice;
        public Dictionary<int, (StepResult Result, uint Hash)> Tried = new();   // move index -> what it led to
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    private static double R(double x) => Math.Round(x, 4);
    private static bool Live(StepResult r) => r is StepResult.Ready or StepResult.Choice;

    /// <summary>The game's own checksum of the current combat state (cards in every pile, creatures, powers, random-number state, ...).</summary>
    private static uint Hash()
    {
        RunState state = RunManager.Instance.DebugOnlyGetState()!;
        // a checksum tracker of our own, outside the saved objects: hashing with the run's tracker would change its
        // write buffer, and every restore would then have to write that buffer back (which would distort the timing)
        _hasher ??= new ChecksumTracker(new NetSingleplayerGameService(), state);
        return _hasher.GenerateChecksum(NetFullCombatState.FromRun(state, null));
    }

    private static ChecksumTracker? _hasher;

    public static Dictionary<string, object?> Run(double seconds, int seed)
    {
        var res = new Dictionary<string, object?>();
        string? refused = Precheck();
        if (refused != null) { res["refused"] = refused; return res; }

        string before = Board.Summary();
        uint hashBefore = Hash();
        res["position"] = before;
        Board.SetRoots();
        ResetCounters();
        Snapshot.Snap s0 = Snapshot.Save();
        if (Snapshot.LayoutMismatches != 0) { res["refused"] = "memory layout check failed: " + string.Join(" | ", Snapshot.LayoutErrors); return res; }

        Random rng = new Random(seed);
        string? failure = null;
        int changed = -1, discarded = 0;
        bool drained = true;
        try
        {
            Board.EnterBlind();
            Snapshot.StripReport strip = Snapshot.StripUi(s0, apply: true);
            res["net_refs_swapped"] = Board.NetRefsSwapped;
            res["net_refs_skipped"] = Board.NetRefsSkipped;
            res["ui_node_refs_cleared"] = strip.NodeRefsCleared;
            res["ui_events_detached"] = strip.DelegatesChanged;

            // the search root: the position with the screen links stripped and single-player rules switched on
            long t = Stopwatch.GetTimestamp();
            Snapshot.Snap s1 = Snapshot.Save();
            res["first_save_ms"] = R(Ms(Stopwatch.GetTimestamp() - t));
            res["objects"] = s1.Count;
            res["kb"] = s1.Bytes / 1024;
            res["root_hash_same_as_before"] = Hash() == hashBefore;
            res["root_moves"] = Board.ListMoves().Count;

            Playouts(res, s1, rng, seconds / 2, ref discarded);
            Tree(res, s1, rng, seconds / 2, ref discarded);
        }
        catch (Exception e) { failure = e.ToString(); }
        finally
        {
            try { drained = Board.Drain(200000); if (!drained) discarded += Board.DiscardPending(); } catch (Exception e) { failure ??= "drain: " + e; }
            try { changed = Snapshot.Restore(s0); } catch (Exception e) { failure = "RESTORE FAILED: " + e + " | earlier: " + failure; }
            Board.LeaveBlind();
        }

        string restored = Board.Summary();
        res["restore_wrote_objects"] = changed;
        res["restored_same_text"] = restored == before;
        res["restored_same_hash"] = Hash() == hashBefore;
        res["ready_again"] = Board.WhyCannotSearch() ?? "yes";
        res["callbacks_run"] = Board.CallbacksRun;
        res["callback_errors"] = Board.CallbackErrors;
        res["drained"] = drained;
        res["discarded"] = discarded;
        res["layout_checked"] = Snapshot.LayoutChecked;
        res["layout_mismatches"] = Snapshot.LayoutMismatches;
        res["failure"] = failure;
        res["errors"] = Board.Errors.ToArray();
        if (failure != null) Log.Error("DeepSpire[dev]: search check failure: " + failure);
        foreach (string e in Board.Errors) Log.Error("DeepSpire[dev]: error during search: " + e);
        return res;
    }

    /// <summary>Random games to the end of the fight; the first one is played a second time and must come out identical.</summary>
    private static void Playouts(Dictionary<string, object?> res, Snapshot.Snap root, Random rng, double seconds, ref int discarded)
    {
        int playouts = 0, won = 0, lost = 0, stuck = 0, choices = 0;
        long steps = 0, cardSteps = 0, endSteps = 0, restoreTicks = 0, restoreObjects = 0, cardTicks = 0, endTicks = 0, otherTicks = 0;
        Dictionary<string, int> stuckWhy = new();
        List<int> firstLine = new();
        StepResult firstResult = StepResult.Stuck;
        uint firstHash = 0;
        Stopwatch wall = Stopwatch.StartNew();
        while (wall.Elapsed.TotalSeconds < seconds)
        {
            long t = Stopwatch.GetTimestamp();
            restoreObjects += Snapshot.Restore(root);
            restoreTicks += Stopwatch.GetTimestamp() - t;
            StepResult r = StepResult.Ready;
            for (int k = 0; k < 400 && Live(r); k++)
            {
                List<Move> moves = Board.ListMoves();
                int pick = rng.Next(moves.Count);
                if (playouts == 0) firstLine.Add(pick);
                Move m = moves[pick];
                t = Stopwatch.GetTimestamp();
                r = Board.Step(m);
                long dt = Stopwatch.GetTimestamp() - t;
                steps++;
                if (m.Kind == MoveKind.PlayCard) { cardTicks += dt; cardSteps++; }
                else if (m.Kind == MoveKind.EndTurn) { endTicks += dt; endSteps++; }
                else otherTicks += dt;
                if (r == StepResult.Choice) choices++;
            }
            if (playouts == 0) { firstResult = r; firstHash = Hash(); }
            playouts++;
            if (r == StepResult.Won) won++;
            else if (r == StepResult.Lost) lost++;
            else
            {
                stuck++;
                string why = Live(r) ? "step limit" : Board.S.Stuck ?? "?";
                stuckWhy[why] = stuckWhy.GetValueOrDefault(why) + 1;
                if (!Board.Drain(200000)) discarded += Board.DiscardPending();
            }
        }

        // the same line once more: the random numbers were restored too, so the end position must be the same
        Snapshot.Restore(root);
        StepResult again = StepResult.Ready;
        bool sameMoves = true;
        foreach (int pick in firstLine)
        {
            if (!Live(again)) break;
            List<Move> moves = Board.ListMoves();
            if (pick >= moves.Count) { sameMoves = false; break; }
            again = Board.Step(moves[pick]);
        }
        bool identical = sameMoves && again == firstResult && Hash() == firstHash;
        if (!Live(again) && again != StepResult.Won && again != StepResult.Lost && !Board.Drain(200000)) discarded += Board.DiscardPending();

        res["playouts"] = playouts;
        res["playouts_won"] = won;
        res["playouts_lost"] = lost;
        res["playouts_stuck"] = stuck;
        res["playouts_stuck_why"] = stuckWhy;
        res["playout_steps"] = steps;
        res["playout_card_choices"] = choices;
        res["playout_replay_identical"] = identical;
        res["playout_restore_ms"] = playouts > 0 ? R(Ms(restoreTicks) / playouts) : -1;
        res["playout_restore_objects"] = playouts > 0 ? restoreObjects / playouts : -1;
        res["step_ms"] = steps > 0 ? R(Ms(cardTicks + endTicks + otherTicks) / steps) : -1;
        res["step_card_ms"] = cardSteps > 0 ? R(Ms(cardTicks) / cardSteps) : -1;
        res["step_end_turn_ms"] = endSteps > 0 ? R(Ms(endTicks) / endSteps) : -1;
        res["playout_seconds"] = R(wall.Elapsed.TotalSeconds);
    }

    /// <summary>
    /// What a tree search does for every new node: go back to some earlier saved position, play one move, save the result.
    /// Every time a saved position is gone back to, the game's checksum must be the one it had when it was saved.
    /// </summary>
    private static void Tree(Dictionary<string, object?> res, Snapshot.Snap root, Random rng, double seconds, ref int discarded)
    {
        Snapshot.Restore(root);
        List<Node> nodes = new() { new Node { Snap = root, Hash = Hash(), IsChoice = false } };
        long restoreTicks = 0, stepTicks = 0, saveTicks = 0, restoreObjects = 0, savedObjects = 0, savedBytes = 0;
        int cycles = 0, saves = 0, ended = 0, stuck = 0, hashMismatch = 0, fromChoice = 0, fromChoiceMismatch = 0;
        int repeats = 0, repeatMismatch = 0, repeatMismatchFromChoice = 0, moveListDiffers = 0;
        Dictionary<string, int> stuckWhy = new();
        Stopwatch wall = Stopwatch.StartNew();
        while (wall.Elapsed.TotalSeconds < seconds)
        {
            Node from = nodes[rng.Next(nodes.Count)];
            long t = Stopwatch.GetTimestamp();
            restoreObjects += Snapshot.Restore(from.Snap);
            restoreTicks += Stopwatch.GetTimestamp() - t;
            if (from.IsChoice) fromChoice++;
            if (Hash() != from.Hash) { hashMismatch++; if (from.IsChoice) fromChoiceMismatch++; }

            List<Move> moves = Board.ListMoves();
            // one time in three, repeat a move already tried from this position: it must lead to the same position again
            int pick = from.Tried.Count > 0 && rng.Next(3) == 0 ? from.Tried.Keys.ElementAt(rng.Next(from.Tried.Count)) : rng.Next(moves.Count);
            if (pick >= moves.Count) { moveListDiffers++; continue; }
            Move m = moves[pick];
            t = Stopwatch.GetTimestamp();
            StepResult r = Board.Step(m);
            stepTicks += Stopwatch.GetTimestamp() - t;
            cycles++;

            if (r != StepResult.Stuck)
            {
                (StepResult Result, uint Hash) now = (r, Hash());
                if (from.Tried.TryGetValue(pick, out (StepResult Result, uint Hash) earlier))
                {
                    repeats++;
                    if (earlier != now) { repeatMismatch++; if (from.IsChoice) repeatMismatchFromChoice++; }
                }
                else from.Tried[pick] = now;
            }

            if (Live(r))
            {
                t = Stopwatch.GetTimestamp();
                Snapshot.Snap s = Snapshot.Save();
                saveTicks += Stopwatch.GetTimestamp() - t;
                saves++; savedObjects += s.Count; savedBytes += s.Bytes;
                Node n = new Node { Snap = s, Hash = Hash(), IsChoice = r == StepResult.Choice };
                if (nodes.Count < MaxNodes) nodes.Add(n);
                else nodes[1 + rng.Next(nodes.Count - 1)] = n;      // keep the root, replace a random other one
            }
            else if (r is StepResult.Won or StepResult.Lost) ended++;
            else
            {
                stuck++;
                string why = Board.S.Stuck ?? "?";
                stuckWhy[why] = stuckWhy.GetValueOrDefault(why) + 1;
                if (!Board.Drain(200000)) discarded += Board.DiscardPending();
            }
        }

        res["tree_cycles"] = cycles;
        res["tree_saves"] = saves;
        res["tree_ended"] = ended;
        res["tree_stuck"] = stuck;
        res["tree_stuck_why"] = stuckWhy;
        res["tree_hash_mismatches"] = hashMismatch;
        res["tree_from_choice"] = fromChoice;
        res["tree_from_choice_mismatches"] = fromChoiceMismatch;
        res["tree_repeats"] = repeats;
        res["tree_repeat_mismatches"] = repeatMismatch;
        res["tree_repeat_mismatches_from_choice"] = repeatMismatchFromChoice;
        res["tree_move_list_differs"] = moveListDiffers;
        res["tree_restore_ms"] = cycles > 0 ? R(Ms(restoreTicks) / cycles) : -1;
        res["tree_restore_objects"] = cycles > 0 ? restoreObjects / cycles : -1;
        res["tree_step_ms"] = cycles > 0 ? R(Ms(stepTicks) / cycles) : -1;
        res["tree_save_ms"] = saves > 0 ? R(Ms(saveTicks) / saves) : -1;
        res["tree_save_objects"] = saves > 0 ? savedObjects / saves : -1;
        res["tree_save_kb"] = saves > 0 ? savedBytes / saves / 1024 : -1;
        res["tree_node_ms"] = cycles > 0 ? R(Ms(restoreTicks + stepTicks + saveTicks) / cycles) : -1;
        res["tree_seconds"] = R(wall.Elapsed.TotalSeconds);
    }

    private static string? Precheck()
    {
        if (!Patches.Installed) return "patches are not installed";
        if (!Board.HasQueueAccess) return "cannot reach Godot's continuation queue";
        if (Snapshot.LayoutMismatches != 0) return "memory layout check failed: " + string.Join(" | ", Snapshot.LayoutErrors);
        Board.Drain(200000);     // run the queue empty first, so no continuation is left hanging when the snapshot is taken
        string? why = Board.WhyCannotSearch();
        return why == null ? null : "cannot search right now: " + why;
    }

    private static void ResetCounters()
    {
        Board.S.Outcome = 0; Board.S.Stuck = null; Board.S.Pending.Clear();
        Board.CallbacksRun = 0; Board.CallbackErrors = 0; Board.StepsDone = 0; Board.Errors.Clear();
    }
}
#endif
