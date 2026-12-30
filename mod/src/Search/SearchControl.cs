using System;
using System.Collections.Generic;
using System.Diagnostics;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using DeepSpire.Core;
using DeepSpire.Solver;

namespace DeepSpire.Search;

/// <summary>
/// The search-control layer: decides when the tree grows and when it does not. Runs only in the solver.
///
/// Begin    the solver has just arrived at a new position of the fight: take it as the first position of the tree.
///          If the tree of the previous position already holds this position (the player made a move the search
///          had looked at), the part below it is kept.
/// RunSlice search for a short while. The solver calls this again and again until told otherwise:
///            - a message from the player's game is waiting  -> stops at once (the caller's `interrupted`)
///            - every line was followed to its end           -> nothing left to do
///            - the tree is at its memory limit              -> pauses (until the next position)
///            - the computer is short of free memory         -> pauses, looks again once a second
/// End      the position is about to change: the tree is kept for Begin.
/// Drop     the fight is over or gone: the tree is thrown away.
///
/// Between two slices the game is exactly as the hand-over left it: every slice enters blind mode, searches, puts
/// the real position back and leaves blind mode. So the game's own per-frame code never sees a search position.
/// </summary>
internal static class SearchControl
{
    // ---- the limits ----
    public static long TreeLimitBytes = 8L << 30;      // the tree grows only while it is smaller than this
    public static long KeepFreeBytes = 1L << 30;       // ... and only while the computer has at least this much memory available
    public static int RoundCap = 100;                  // a line that reaches this round counts as lost
    public static bool StoreLeaves = false;            // see Tree.StoreLeaves; may be changed while a search runs
    public static double ReportSeconds = 0.25;         // how often a result is sent while the search runs
    public static float Cpuct = 0.7f;                  // see Tree: how much the search spreads out instead of following the best line

    // ---- what the tree is built from ----
    public static IEvaluator Evaluator = new StandInEvaluator();
    public static IMoveFilter Filter = new AllowAllMoves();

    private const int FindBudget = 300;                // positions looked at when searching the old tree for the new position
    private const long CollectAfterDropping = 256L << 20;

    private static bool _usable;
    private static Tree? _tree;
    private static Snapshot.Snap? _real;               // the real position, as the hand-over left it
    private static int _position;
    private static int _hpNow;
    private static string _note = "";
    private static string _paused = "";
    private static bool _reportDue;
    private static long _lastReport, _lastMemoryLook;
    private static long _simulationsAtBegin;
    private static readonly Stopwatch Searched = new();   // time spent searching the current position

    /// <summary>Once, when the solver starts.</summary>
    public static void Init()
    {
        try
        {
            // the player's game comes first on this computer
            using (Process self = Process.GetCurrentProcess()) self.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception e) { Log.Error($"DeepSpire[solver]: could not lower the process priority: {e.Message}"); }

        try
        {
            bool layout = Snapshot.SelfTest(out string detail);
            Log.Info($"DeepSpire[solver]: layout self-test: {detail}");
            Patches.Install();
            Scoring.Load();
            FightMirror.AfterSetUp = Scoring.FightStarted;
            _usable = layout;
            ReadDevSwitches();
            Log.Info(FormattableString.Invariant(
                $"DeepSpire[solver]: search ready: tree limit {TreeLimitBytes >> 20} MB, keep free {KeepFreeBytes >> 20} MB, store leaves {StoreLeaves}, cpuct {Cpuct}, memory available now {AvailableBytes() >> 20} MB (engine report: {MemoryReport()})"));
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire[solver]: the search cannot be used: {e}");
        }
    }

    /// <summary>True while RunSlice has something to do right now.</summary>
    public static bool CanSearch => _tree != null && _real != null && _paused == "" && !_tree.Root.Exhausted;

    /// <summary>True while the search is paused for lack of free memory and should be looked at again later.</summary>
    public static bool WaitingForMemory => _tree != null && _real != null && _paused == "memory";

    /// <summary>True if a result is waiting to be sent although the search is not running (it just finished or paused).</summary>
    public static bool ReportWaiting => _tree != null && _real != null && _reportDue;

    // ---------- a new position ----------

    /// <summary>
    /// The game stands at a new position (number `position`) of the fight. actionsSince / choicesSince: how many
    /// player actions and card-choice answers the hand-over brought since the previous position.
    /// </summary>
    public static void Begin(int position, int actionsSince, int choicesSince)
    {
        actionsSince += _passedActions;
        choicesSince += _passedChoices;
        _passedActions = _passedChoices = 0;
        Tree? old = _tree;
        _tree = null;
        _real = null;
        _position = position;
        _paused = "";
        _note = "";
        if (!_usable) return;

        string? why = Precheck();
        if (why != null)
        {
            Log.Info($"DeepSpire[solver]: position {position} is not searched: {why}");
            return;
        }

        Board.SetRoots();
        Board.S.Outcome = 0; Board.S.Stuck = null; Board.S.Pending.Clear();
        Snapshot.Snap real = Snapshot.Save();
        if (Snapshot.LayoutMismatches != 0)
        {
            _usable = false;
            Log.Error("DeepSpire[solver]: memory layout check failed, the search is switched off: " + string.Join(" | ", Snapshot.LayoutErrors));
            return;
        }

        long clock = Stopwatch.GetTimestamp();
        Tree? tree = null;
        try
        {
            Board.EnterBlind();
            Snapshot.StripUi(real, apply: true);
            // the first position of the tree: the real position with the screen links stripped and single-player rules switched on
            Snapshot.Snap first = Snapshot.Save();
            uint hash = Board.Hash();
            _hpNow = Scoring.Capture().Hp;

            if (old != null)
            {
                long before = old.Nodes, bytesBefore = old.Bytes;
                bool allTried = old.AllRootMovesTried;
                Node? found = old.Find(hash, actionsSince, FindBudget, out int looked);
                Snapshot.Restore(first);   // Find went through positions of the old tree: stand at the real one again
                if (found != null && old.Rebase(found, first))
                {
                    tree = old;
                    _note = $"kept {old.Nodes} of {before} positions (found after looking at {looked})";
                    if (bytesBefore - old.Bytes > CollectAfterDropping) GC.Collect();
                }
                else if (found != null) _note = "kept nothing: the position was found in the old tree but its moves differ";
                else if (allTried && actionsSince == 1 && choicesSince == 0)
                {
                    // one plain action, and the search had tried every move of the old position: its result should have been there
                    _note = $"kept nothing: NOT FOUND among {looked} positions although every move of the old position had been tried";
                    Log.Error($"DeepSpire[solver]: position {position}: the search's own result of the player's action differs from the game's");
                }
                else _note = $"kept nothing: not in the old tree ({looked} positions looked at, {actionsSince} actions and {choicesSince} choices since)";
            }
            else _note = "new tree";

            _rootObjects = first.Count;
            _rootBytes = first.Bytes;
#if DEBUG
            if (old == null && MegaCrit.Sts2.Core.Helpers.CommandLineHelper.HasArg("deepspire-dev-snapshot-report")) DevSnapshotReport();
#endif
            tree ??= new Tree(first, Evaluator, Filter);
            tree.StoreLeaves = StoreLeaves;
            tree.RoundCap = RoundCap;
            tree.Cpuct = Cpuct;
        }
        catch (Exception e)
        {
            tree = null;
            Log.Error($"DeepSpire[solver]: could not start the search at position {position}: {e}");
        }
        finally
        {
            LeaveBlind(real);
        }
        if (tree == null) return;

        _tree = tree;
        _real = real;
        _simulationsAtBegin = tree.Simulations;
        Searched.Reset();
        _reportDue = true;
        _lastReport = 0;
        _lastMemoryLook = 0;
        Log.Info(FormattableString.Invariant(
            $"DeepSpire[solver]: search begins at position {position}: {_note}; {tree.Root.Children?.Length ?? 0} moves, stored position {_rootObjects} objects {_rootBytes >> 10} KB, set up in {Stopwatch.GetElapsedTime(clock).TotalMilliseconds:F1} ms"));
    }

    private static string? Precheck()
    {
        if (!Patches.Installed) return "patches are not installed";
        if (!Board.HasQueueAccess) return "cannot reach Godot's continuation queue";
        Board.Drain(200000);   // run the queue empty first, so no continuation is left hanging when the position is stored
        return Board.WhyCannotSearch();
    }

    /// <summary>Puts the real position back and leaves blind mode.</summary>
    private static void LeaveBlind(Snapshot.Snap real)
    {
        try { if (!Board.Drain(200000)) Board.DiscardPending(); }
        catch (Exception e) { Log.Error($"DeepSpire[solver]: emptying the queue after a search slice failed: {e}"); }
        try { Snapshot.Restore(real); }
        catch (Exception e)
        {
            // the copy can no longer be trusted to stand at the real position
            Log.Error($"DeepSpire[solver]: PUTTING THE REAL POSITION BACK FAILED: {e}");
            _usable = false; _tree = null; _real = null;
        }
        Board.LeaveBlind();
        foreach (string line in Later) Log.Info(line);
        Later.Clear();
    }

    // in blind mode only errors are written to the log; what the search has to say is kept until blind mode is left
    private static readonly List<string> Later = new();

    private static void Say(string line)
    {
        if (Board.Blind) Later.Add(line);
        else Log.Info(line);
    }

    /// <summary>
    /// The game arrived at a position that is not searched because a newer one is already waiting. What led to it
    /// is remembered, so that Begin knows how far the next position is from the one the tree stands at.
    /// </summary>
    public static void Passed(int actions, int choices)
    {
        _passedActions += actions;
        _passedChoices += choices;
    }

    private static int _passedActions, _passedChoices;
    private static int _rootObjects;
    private static long _rootBytes;

#if DEBUG
    /// <summary>What a stored position consists of, by type, and how the biggest types are reached. Written with the error level because blind mode hides the rest.</summary>
    private static void DevSnapshotReport()
    {
        List<(string Type, int Count, long Bytes)> rows = Snapshot.Histogram(out bool complete);
        rows.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        System.Text.StringBuilder text = new($"snapshot report (complete {complete}):");
        for (int i = 0; i < rows.Count && i < 40; i++) text.Append($"\n   {rows[i].Bytes >> 10,6} KB {rows[i].Count,6} x {rows[i].Type}");
        HashSet<string> top = new();
        for (int i = 0; i < rows.Count && i < 25; i++) top.Add(rows[i].Type);
        foreach (string path in Snapshot.FirstPaths(t => top.Contains(t.ToString()), 25)) text.Append("\n   path: " + path);
        foreach (string path in Snapshot.PathsTo(o => o is MegaCrit.Sts2.Core.Runs.RunState or MegaCrit.Sts2.Core.Combat.CombatState, 20, 14))
            text.Append("\n   state: " + path);
        Later.Add("DeepSpire[solver]: " + text);
    }
#endif

    /// <summary>The position is about to change. The tree is kept: Begin looks in it for the new position.</summary>
    public static void End()
    {
        _real = null;
        _reportDue = false;
    }

    /// <summary>The fight is over, was left, or could not be followed: nothing of the tree can be used again.</summary>
    public static void Drop()
    {
        bool big = _tree != null && _tree.Bytes > CollectAfterDropping;
        if (_tree != null) LogStats("dropped");
        _tree = null;
        _real = null;
        _reportDue = false;
        _passedActions = _passedChoices = 0;
        if (big) GC.Collect();
    }

    // ---------- searching ----------

    /// <summary>
    /// Searches for up to `milliseconds`, or until `interrupted` says so. Returns a result when one is due to be
    /// sent to the player's game, else null.
    /// </summary>
    public static SearchResult? RunSlice(double milliseconds, Func<bool> interrupted)
    {
        Tree? tree = _tree;
        Snapshot.Snap? real = _real;
        if (tree == null || real == null) return null;
        tree.StoreLeaves = StoreLeaves;
        tree.RoundCap = RoundCap;

        long now = Stopwatch.GetTimestamp();
        if (_lastMemoryLook == 0 || Stopwatch.GetElapsedTime(_lastMemoryLook, now).TotalSeconds >= (_paused == "memory" ? 1.0 : ReportSeconds))
        {
            _lastMemoryLook = now;
            LookAtMemory(tree);
        }

        bool search = _paused == "" && !tree.Root.Exhausted;
        if (!search && !_reportDue) return null;

        SearchResult? result = null;
        long end = now + (long)(milliseconds * Stopwatch.Frequency / 1000);
        Board.EnterBlind(swapNetService: false);
        try
        {
            if (search)
            {
                Searched.Start();
                int n = 0;
                while (true)
                {
                    if (!tree.Simulate()) { _reportDue = true; break; }
                    if ((++n & 15) == 0 && tree.Bytes >= TreeLimitBytes) { Pause("tree"); break; }
                    if (interrupted() || Stopwatch.GetTimestamp() >= end) break;
                }
                Searched.Stop();
                if (tree.Root.Exhausted) _reportDue = true;
            }
            if (_reportDue || Stopwatch.GetElapsedTime(_lastReport).TotalSeconds >= ReportSeconds)
            {
                result = MakeResult(tree);
                _reportDue = false;
                _lastReport = Stopwatch.GetTimestamp();
            }
        }
        catch (Exception e)
        {
            Searched.Stop();
            Log.Error($"DeepSpire[solver]: the search failed at position {_position} and is stopped for it: {e}");
            _tree = null;
            result = null;
        }
        finally
        {
            LeaveBlind(real);
        }
        if (result != null && (result.Exhausted || result.Paused != "")) LogStats(result.Exhausted ? "exhausted" : "paused: " + result.Paused);
        return result;
    }

    private static void Pause(string why)
    {
        if (_paused == why) return;
        _paused = why;
        _reportDue = true;
        Say($"DeepSpire[solver]: search paused ({why}) at position {_position}");
    }

    /// <summary>The two memory conditions, looked at live.</summary>
    private static void LookAtMemory(Tree tree)
    {
        if (tree.Bytes >= TreeLimitBytes) { Pause("tree"); return; }
        long available = AvailableBytes();
        if (available >= 0 && available < KeepFreeBytes) { Pause("memory"); return; }
        if (_paused != "")
        {
            Say($"DeepSpire[solver]: search resumes at position {_position} (was paused: {_paused})");
            _paused = "";
            _reportDue = true;
        }
    }

    /// <summary>
    /// Memory the computer can still hand out right now, in bytes; -1 if the engine cannot tell.
    /// The engine reports two numbers, and which of them is this one depends on the system: on Windows "free" is
    /// the physical memory not in use ("available" there is a fixed total that never changes); elsewhere
    /// "available" is the memory that can be had, and "free" leaves out what the system can give back at once.
    /// </summary>
    public static long AvailableBytes()
    {
        try
        {
            Godot.Collections.Dictionary info = OS.GetMemoryInfo();
            string key = OS.GetName() == "Windows" ? "free" : "available";
            return info.TryGetValue(key, out Variant value) ? value.AsInt64() : -1;
        }
        catch { return -1; }
    }

    /// <summary>Everything the engine reports about memory, for the log.</summary>
    private static string MemoryReport()
    {
        try
        {
            Godot.Collections.Dictionary info = OS.GetMemoryInfo();
            List<string> parts = new();
            foreach (Variant key in info.Keys) parts.Add($"{key} {info[key].AsInt64() >> 20} MB");
            return string.Join(", ", parts);
        }
        catch (Exception e) { return e.Message; }
    }

    // ---------- the result ----------

    /// <summary>What the tree says now. Must be called in blind mode (move descriptions are read off positions).</summary>
    private static SearchResult MakeResult(Tree tree)
    {
        List<Node> line = tree.Line(out LineEnd ends);
        double seconds = Searched.Elapsed.TotalSeconds;
        SearchResult r = new()
        {
            Position = _position,
            Ends = ends,
            Exhausted = tree.Root.Exhausted,
            Paused = _paused,
            Nodes = tree.Nodes,
            NodesPerSecond = seconds > 0 ? (tree.Simulations - _simulationsAtBegin) / seconds : 0,
            TreeBytes = tree.Bytes,
            HpNow = _hpNow,
            Note = _note,
        };
        if (ends != LineEnd.Open)
        {
            Outcome end = line.Count > 0 ? line[^1].Best : tree.Root.Best;
            r.HpEnd = end.Hp;
            r.Score = Math.Round(end.Score, 2);
            r.EndRound = end.Round;
            if (!end.Won) r.EnemyHpEnd = end.EnemyHp;
        }
        else if (Scoring.ScoreOfValue(tree.Root.Q) is double predicted) r.Score = Math.Round(predicted, 2);
        foreach (Node n in line) r.Line.Add(tree.Describe(n));
        return r;
    }

    private static void LogStats(string what)
    {
        Tree? t = _tree;
        if (t == null) return;
        double ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        double seconds = Searched.Elapsed.TotalSeconds;
        long sims = t.Simulations - _simulationsAtBegin;
        string dead = t.Dead == 0 ? "" : "; dead why: " + string.Join(", ", System.Linq.Enumerable.Select(t.DeadWhy, p => p.Key + " x" + p.Value));
        Log.Info(FormattableString.Invariant(
            $"DeepSpire[solver]: tree {what} at position {_position}: {t.Nodes} positions, {t.Snapshots} stored, {t.Bytes >> 20} MB, ") +
            FormattableString.Invariant($"wins {t.Wins} losses {t.Losses} dead {t.Dead} inconsistent {t.Inconsistent}, ") +
            FormattableString.Invariant($"this position: {sims} simulations in {seconds:F2} s ({(seconds > 0 ? sims / seconds : 0):F0}/s); ") +
            FormattableString.Invariant($"totals ms: restore {ms(t.TicksRestore):F0} step {ms(t.TicksStep):F0} save {ms(t.TicksSave):F0} evaluate {ms(t.TicksEvaluate):F0}, replays {t.Replays}; ") +
            FormattableString.Invariant($"process {GC.GetTotalMemory(false) >> 20} MB managed, available {AvailableBytes() >> 20} MB{dead}"));
        foreach (string e in Board.Errors) Log.Error("DeepSpire[solver]: error during search: " + e);
        Board.Errors.Clear();
    }

    private static void ReadDevSwitches()
    {
#if DEBUG
        // for the developer's test runs: limits small enough to be reached in a test
        if (MegaCrit.Sts2.Core.Helpers.CommandLineHelper.HasArg("deepspire-dev-store-leaves")) StoreLeaves = true;
        if (long.TryParse(MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("deepspire-dev-tree-limit-mb"), out long tree) && tree > 0) TreeLimitBytes = tree << 20;
        if (long.TryParse(MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("deepspire-dev-keep-free-mb"), out long free) && free > 0) KeepFreeBytes = free << 20;
        if (float.TryParse(MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("deepspire-dev-cpuct"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float c) && c > 0) Cpuct = c;
#endif
    }
}
