#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using DeepSpire.Core;
using DeepSpire.Link;
using DeepSpire.Solver;

namespace DeepSpire.Dev;

/// <summary>
/// Developer tool. Exists only in Debug builds.
/// Purpose: check the hand-over of fights to the solver from end to end without a person playing. This copy of the
/// game takes the part of the player's game: it plays recorded fights back one after another, as if a player were
/// playing them. Everything else is the real thing: the mod notices the fight, hands each position to the solver it
/// started, and the solver reports back. Before every recorded card / potion / end-turn the playback waits until
/// the solver reports that it stands at that same position, and notes how that went.
/// Switch: start the game with
///   --deepspire-dev-play=LIST.txt            a text file, one recording (.mcr) per line, played in that order
///   --deepspire-dev-play-out=RESULT.json
///   [--deepspire-dev-play-free-rounds=N]     in the first N rounds of every fight do not wait for the solver:
///                                            positions pile up, and the solver's first sync is in mid-fight
///   [--deepspire-dev-corrupt=N]              the Nth hand-over is sent cut in half (to see a failed sync)
///   [--deepspire-dev-play-hold=SECONDS]      stay in each fight that long after its recording has been played
///                                            (to measure what an idle solver with a loaded fight costs)
///   [--deepspire-dev-play-think=SECONDS]     at every position, once the solver is synced, give its search that
///                                            long (less if it finishes) and note what it has found by then
///   [--deepspire-dev-foreign-hook]           hook RunManager.CleanUp the way another mod might. The game then runs
///                                            a recompiled CleanUp in which small functions it calls can be inlined,
///                                            so hooks on those functions (CombatManager.Reset) are never reached
/// The process writes the result file and quits.
/// </summary>
internal static class DevPlayback
{
    private const double WaitSeconds = 120;   // how long one position may take, the solver's loading included

    private static SceneTree _tree = null!;
    private static string _out = "";
    private static int _freeRounds;
    private static double _holdSeconds;
    private static double _thinkSeconds;
    private static List<Dictionary<string, object?>> _positions = new();

    public static bool Requested => CommandLineHelper.HasArg("deepspire-dev-play");

    public static void Start(SceneTree tree)
    {
        string? list = CommandLineHelper.GetValue("deepspire-dev-play");
        if (string.IsNullOrEmpty(list)) return;
        _tree = tree;
        _out = CommandLineHelper.GetValue("deepspire-dev-play-out") ?? (list + ".result.json");
        int.TryParse(CommandLineHelper.GetValue("deepspire-dev-play-free-rounds"), out _freeRounds);
        if (int.TryParse(CommandLineHelper.GetValue("deepspire-dev-corrupt"), out int corrupt)) PositionSender.DevCorruptHandOver = corrupt;
        double.TryParse(CommandLineHelper.GetValue("deepspire-dev-play-hold"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _holdSeconds);
        double.TryParse(CommandLineHelper.GetValue("deepspire-dev-play-think"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _thinkSeconds);
        Log.Info($"DeepSpire[dev]: playback requested, list {list}, result {_out}");
        FightMirror.Init(tree);
        _ = Run(list);
    }

    /// <summary>Stands in for another mod that was loaded before ours and hooks RunManager.CleanUp (JmcModLib does that).</summary>
    internal static void InstallForeignHook()
    {
        if (!CommandLineHelper.HasArg("deepspire-dev-foreign-hook")) return;
        new HarmonyLib.Harmony("DeepSpire.Dev.Foreign").Patch(
            HarmonyLib.AccessTools.Method(typeof(MegaCrit.Sts2.Core.Runs.RunManager), nameof(MegaCrit.Sts2.Core.Runs.RunManager.CleanUp)),
            postfix: new HarmonyLib.HarmonyMethod(typeof(DevPlayback), nameof(ForeignHook)));
        Log.Info("DeepSpire[dev]: foreign hook on RunManager.CleanUp installed");
    }

    private static void ForeignHook() { }

    private static async Task Run(string list)
    {
        Stopwatch clock = Stopwatch.StartNew();
        List<Dictionary<string, object?>> fights = new();
        string error = "";
        try
        {
            while (NGame.Instance?.MainMenu == null) await NextFrame();
            for (int i = 0; i < 30; i++) await NextFrame();
            SaveManager.Instance.PrefsSave.FastMode = FastModeType.Instant;   // in memory only: no animation waits in the playback
            Engine.MaxFps = 0;                                                // so the measured times are not rounded up to whole frames

            FightMirror.BeforePlayerAction = action => WaitForSolver("before " + action);
            foreach (string file in File.ReadAllLines(list).Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                _positions = new List<Dictionary<string, object?>>();
                FightMirror.Result r = await FightMirror.Sync(File.ReadAllBytes(file), 900);
                // a recording cut at the start of a turn ends in a position the player would be looking at
                if (r.Ok && CombatManager.Instance.IsInProgress) await WaitForSolver("end of recording");
                fights.Add(new Dictionary<string, object?>
                {
                    ["file"] = Path.GetFileName(file),
                    ["playback_ok"] = r.Ok,
                    ["playback_error"] = r.Error,
                    ["playback_checksums"] = $"{r.ChecksumsMatched}/{r.ChecksumsTotal}",
                    ["inputs"] = r.InputsTotal,
                    ["positions"] = _positions,
                });
                Log.Info($"DeepSpire[dev]: playback of {Path.GetFileName(file)} done, ok {r.Ok}, {_positions.Count} positions waited for");
                if (_holdSeconds > 0)
                {
                    Log.Info($"DeepSpire[dev]: holding for {_holdSeconds} s");
                    Engine.MaxFps = 60;
                    await Task.Delay(TimeSpan.FromSeconds(_holdSeconds));
                    Engine.MaxFps = 0;
                }
                await FightMirror.Close();   // like the player leaving the fight's room
                for (int i = 0; i < 10; i++) await NextFrame();
            }
        }
        catch (Exception e)
        {
            error = e.ToString();
            Log.Error($"DeepSpire[dev]: playback failed: {e}");
        }

        try
        {
            List<Dictionary<string, object?>> all = fights.SelectMany(f => (List<Dictionary<string, object?>>)f["positions"]!).ToList();
            List<double> syncMs = all.Where(p => (string)p["outcome"]! == "synced").Select(p => (double)p["sync_ms"]!).OrderBy(x => x).ToList();
            var result = new Dictionary<string, object?>
            {
                ["error"] = error,
                ["fights"] = fights.Count,
                ["positions"] = all.Count,
                ["synced"] = all.Count(p => (string)p["outcome"]! == "synced"),
                ["not_synced"] = all.Count(p => (string)p["outcome"]! != "synced"),
                ["sync_ms_min"] = syncMs.Count > 0 ? syncMs[0] : -1,
                ["sync_ms_median"] = syncMs.Count > 0 ? syncMs[syncMs.Count / 2] : -1,
                ["sync_ms_max"] = syncMs.Count > 0 ? syncMs[^1] : -1,
                ["export_ms_max"] = all.Count > 0 ? all.Max(p => (double)p["export_ms"]!) : -1,
                ["bytes_max"] = all.Count > 0 ? all.Max(p => (int)p["bytes"]!) : -1,
                ["hand_overs"] = PositionSender.DevHandOvers,
                ["solver_state_at_end"] = SolverStateMachine.State.ToString(),
                ["seconds_total"] = Math.Round(clock.Elapsed.TotalSeconds, 1),
                ["fight_list"] = fights,
            };
            string? dir = Path.GetDirectoryName(_out);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_out, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Log.Info($"DeepSpire[dev]: playback finished, result {_out}");
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire[dev]: could not write the result: {e}");
        }
        _tree.Quit();
    }

    /// <summary>
    /// The game here is at a position where the player could act. Waits until the mod has handed this very position
    /// to the solver and the solver has answered, and notes the outcome.
    /// </summary>
    private static async Task WaitForSolver(string where)
    {
        int round = CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? -1;
        if (round <= _freeRounds) return;
        Stopwatch clock = Stopwatch.StartNew();
        string outcome;
        while (true)
        {
            SolverState s = SolverStateMachine.State;
            if (s == SolverState.Synced && PositionSender.DevUpToDate) { outcome = "synced"; break; }
            if (s is SolverState.OutOfSync or SolverState.Failed or SolverState.Held) { outcome = s + ": " + SolverStateMachine.FailureReason; break; }
            if (clock.Elapsed.TotalSeconds > WaitSeconds) { outcome = $"no answer within {WaitSeconds} s (solver state {s})"; break; }
            await NextFrame();
        }
        Dictionary<string, object?>? search = null;
        if (outcome == "synced" && _thinkSeconds > 0)
        {
            Stopwatch think = Stopwatch.StartNew();
            while (think.Elapsed.TotalSeconds < _thinkSeconds + 20)
            {
                SearchResult? r = SearchResult.Current;
                if (r != null && (think.Elapsed.TotalSeconds >= _thinkSeconds || r.Exhausted || r.Paused == "tree")) break;
                await NextFrame();
            }
            SearchResult? found = SearchResult.Current;
            search = found == null ? new Dictionary<string, object?> { ["none"] = true } : new Dictionary<string, object?>
            {
                ["ends"] = found.Ends.ToString(),
                ["exhausted"] = found.Exhausted,
                ["paused"] = found.Paused,
                ["nodes"] = found.Nodes,
                ["nodes_per_s"] = found.NodesPerSecond,
                ["tree_mb"] = found.TreeBytes >> 20,
                ["hp_now"] = found.HpNow,
                ["hp_end"] = found.HpEnd,
                ["score"] = found.Score,
                ["end_round"] = found.EndRound,
                ["enemy_hp_end"] = found.EnemyHpEnd,
                ["line_moves"] = found.Line.Count,
                ["line"] = string.Join(" | ", found.Line.Take(14).Select(m => m.Kind == "end_turn" ? "END" : m.Kind == "confirm" ? "ok" :
                    (m.Kind == "card" ? "" : m.Kind + " ") + m.Id + m.Suffix + (m.TargetId != null ? ">" + m.TargetId : ""))),
                ["note"] = found.Note,
                ["thought_s"] = Math.Round(think.Elapsed.TotalSeconds, 2),
            };
        }
        _positions.Add(new Dictionary<string, object?>
        {
            ["search"] = search,
            ["number"] = PositionSender.DevNumber,
            ["round"] = round,
            ["where"] = where,
            ["outcome"] = outcome,
            ["bytes"] = PositionSender.DevLastBytes,
            ["export_ms"] = Math.Round(PositionSender.DevLastExportMs, 2),
            ["sync_ms"] = Math.Round(PositionSender.DevLastSyncMs, 1),     // from handing over to the solver's answer
            ["waited_ms"] = Math.Round(clock.Elapsed.TotalMilliseconds, 1),
            ["solver"] = PositionSender.DevLastInfo,
        });
    }

    private static async Task NextFrame() => await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
}
#endif
