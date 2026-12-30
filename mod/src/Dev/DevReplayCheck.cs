#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using DeepSpire.Solver;

namespace DeepSpire.Dev;

/// <summary>
/// Developer tool. Exists only in Debug builds.
/// Purpose: check that a copy of the real game, started without a window, rebuilds a recorded fight (with
/// FightMirror, the same code the solver uses) and reproduces every checksum stored in the recording.
/// Switch: start the game with
///   --deepspire-replay=FILE.mcr --deepspire-out=RESULT.json [--deepspire-timeout=SECONDS] [--deepspire-instant]
///   [--deepspire-search=SECONDS]
/// One recording per process. The process writes the result file and quits.
/// With --deepspire-search the playback stops at the start of every player turn, runs DevSearchCheck there for
/// that many seconds, and then goes on; the checksums after such a stop show whether the search left the game
/// exactly as it found it.
/// </summary>
internal static class DevReplayCheck
{
    private const string ReplayArg = "deepspire-replay";

    private static readonly Stopwatch Clock = new();
    private static SceneTree? _tree;
    private static string _out = "";
    private static string _file = "";
    private static double _timeout = 300;
    private static bool _done;
    private static int _events = -1, _checksums = -1;
    private static double _searchSeconds;                                     // 0 = no search stops
    private static int _lastSearchedRound = -1;
    private static readonly List<Dictionary<string, object?>> Searches = new();

    public static bool Requested => CommandLineHelper.HasArg(ReplayArg);

    public static void Start(SceneTree tree)
    {
        _tree = tree;
        _file = CommandLineHelper.GetValue(ReplayArg) ?? "";
        _out = CommandLineHelper.GetValue("deepspire-out") ?? (_file + ".result.json");
        if (double.TryParse(CommandLineHelper.GetValue("deepspire-timeout"), out double t) && t > 0) _timeout = t;
        Log.Info($"DeepSpire[dev]: replay check requested, file {_file}, result {_out}");
        if (double.TryParse(CommandLineHelper.GetValue("deepspire-search"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double s) && s > 0)
        {
            bool layout = Snapshot.SelfTest(out string detail);
            Log.Info($"DeepSpire[dev]: layout self-test: {detail}");
            Patches.Install();
            Log.Info("DeepSpire[dev]: solver patches installed");
            if (layout) _searchSeconds = s;
        }
        FightMirror.Init(tree);

        Clock.Start();
        tree.ProcessFrame += Watchdog;
        _ = Run();
    }

    private static async Task Run()
    {
        string error = "";
        double secondsToMenu = -1, secondsPlayback = -1;
        try
        {
            // wait until the game shows its main menu, then a little longer so start-up work has settled
            while (NGame.Instance?.MainMenu == null) await NextFrame();
            for (int i = 0; i < 30; i++) await NextFrame();
            secondsToMenu = Clock.Elapsed.TotalSeconds;

            byte[] bytes = File.ReadAllBytes(_file);
            PacketReader reader = new PacketReader();
            reader.Reset(bytes);
            CombatReplay replay = reader.Read<CombatReplay>();   // only for the log; FightMirror reads the bytes itself
            _events = replay.events.Count;
            _checksums = replay.checksumData.Count;
            Log.Info($"DeepSpire[dev]: recording read, game {replay.version} {replay.gitCommit}, {_events} events, {_checksums} checksums, " +
                     $"model hash file {replay.modelIdHash} ours {ModelIdSerializationCache.Hash}");
            for (int i = 0; i < replay.events.Count; i++)
            {
                CombatReplayEvent e = replay.events[i];
                Log.Info($"DeepSpire[dev]: event {i}: {e.eventType} {e.action?.ToString() ?? ""} hook={e.hookId} type={e.gameActionType} resume={e.actionId} choice={e.choiceId} {e.playerChoiceResult?.ToString() ?? ""}");
            }

            if (CommandLineHelper.HasArg("deepspire-instant"))
            {
                // the game's own speed setting that skips its animation waits; set in memory only, for this process
                SaveManager.Instance.PrefsSave.FastMode = FastModeType.Instant;
            }

            FightMirror.BeforePlayerAction = action =>
            {
                if (_searchSeconds > 0) SearchStop("before " + action);
                return Task.CompletedTask;
            };
            Stopwatch playback = Stopwatch.StartNew();
            FightMirror.Result r = await FightMirror.Sync(bytes, _timeout);
            if (!r.Ok) error = r.Error;
            // a recording cut at the start of a turn ends in a position where a search would start
            else if (_searchSeconds > 0 && CombatManager.Instance.IsInProgress) SearchStop("end of recording");
            secondsPlayback = playback.Elapsed.TotalSeconds;
        }
        catch (Exception e)
        {
            error = e.ToString();
            Log.Error($"DeepSpire[dev]: replay check failed: {e}");
        }
        Finish(error, secondsToMenu, secondsPlayback);
    }

    /// <summary>Runs the search check once per round, at the first moment of that round where the player can act.</summary>
    private static void SearchStop(string where)
    {
        CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
        if (combat == null || !CombatManager.Instance.IsInProgress || combat.RoundNumber == _lastSearchedRound) return;
        _lastSearchedRound = combat.RoundNumber;
        Dictionary<string, object?> res;
        try { res = DevSearchCheck.Run(_searchSeconds, seed: 1000 + combat.RoundNumber); }
        catch (Exception e) { res = new Dictionary<string, object?> { ["failure"] = "search check crashed: " + e }; }
        res["round"] = combat.RoundNumber;
        res["where"] = where;
        res["checksums_matched_before"] = FightMirror.Matched;
        Searches.Add(res);
        Log.Info($"DeepSpire[dev]: search stop, round {combat.RoundNumber}, {where}: " + JsonSerializer.Serialize(res));
    }

    private static void Watchdog()
    {
        // FightMirror gives up by itself at the timeout; this is for anything else that hangs
        if (_done || Clock.Elapsed.TotalSeconds < _timeout + 60) return;
        Finish($"timeout after {_timeout + 60} s", -1, -1);
    }

    private static void Finish(string error, double secondsToMenu, double secondsPlayback)
    {
        if (_done) return;
        _done = true;
        try
        {
            string where = "no run";
            int round = -1;
            if (RunManager.Instance.IsInProgress)
            {
                CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
                ActionExecutor exec = RunManager.Instance.ActionExecutor;
                round = combat?.RoundNumber ?? -1;
                where = $"executor paused={exec.IsPaused} running={exec.IsRunning} current={exec.CurrentlyRunningAction?.ToString() ?? "none"}, " +
                        $"side={combat?.CurrentSide.ToString() ?? "none"}, ending1={CombatManager.Instance.EndingPlayerTurnPhaseOne} ending2={CombatManager.Instance.EndingPlayerTurnPhaseTwo}";
            }
            Log.Info($"DeepSpire[dev]: state at the end: {where}");
            var result = new Dictionary<string, object?>
            {
                ["file"] = _file,
                ["error"] = error,
                ["events"] = _events,
                ["checksums_in_file"] = _checksums,
                ["generated"] = FightMirror.Generated,
                ["matched"] = FightMirror.Matched,
                ["mismatched"] = FightMirror.Mismatched,
                ["generated_not_in_file"] = FightMirror.NotInRecording,
                ["in_file_not_generated"] = FightMirror.ExpectedCount - FightMirror.SeenCount,
                ["first_mismatch"] = FightMirror.FirstMismatch,
                ["state_at_end"] = where,
                ["combat_in_progress"] = CombatManager.Instance.IsInProgress,
                ["round"] = round,
                ["fast_mode"] = SaveManager.Instance.PrefsSave.FastMode.ToString(),
                ["seconds_to_main_menu"] = Math.Round(secondsToMenu, 2),
                ["seconds_playback"] = Math.Round(secondsPlayback, 2),
                ["seconds_total"] = Math.Round(Clock.Elapsed.TotalSeconds, 2),
                ["search_seconds_per_stop"] = _searchSeconds,
                ["searches"] = Searches,
            };
            string? dir = Path.GetDirectoryName(_out);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_out, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Log.Info($"DeepSpire[dev]: replay check done, matched {FightMirror.Matched}/{_checksums}, mismatched {FightMirror.Mismatched}, result {_out}");
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire[dev]: could not write the result: {e}");
        }
        _tree!.Quit();
    }

    private static async Task NextFrame() => await _tree!.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
}
#endif
