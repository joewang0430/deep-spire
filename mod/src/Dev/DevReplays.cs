#if DEBUG
using System;
using System.IO;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using DeepSpire.Game;

namespace DeepSpire.Dev;

/// <summary>
/// Developer tool. Exists only in Debug builds.
/// Purpose: collect real fights from the real game, to check that the solver program rebuilds the same position.
/// Switch: put a dev_replays.txt in the mod folder; line 1 is the folder to save to. Without the file nothing happens.
/// What it saves, per fight:
///   ..._rN.mcr     the fight up to the start of the player's turn N (what the mod would hand over at that moment)
///   ..._final.mcr  everything the game recorded, saved just before the game writes its own latest.mcr
/// </summary>
internal static class DevReplays
{
    private static string _dir = "";
    private static string _session = "";
    private static int _fight;
    private static string _name = "";
    private static bool _busy;   // true while we call the game's writer ourselves, so the hook below ignores that call

    public static void Start()
    {
        string modDir = Path.GetDirectoryName(typeof(DevReplays).Assembly.Location) ?? "";
        string flag = Path.Combine(modDir, "dev_replays.txt");
        if (!File.Exists(flag)) return;
        string[] lines = File.ReadAllLines(flag);
        if (lines.Length == 0 || lines[0].Trim().Length == 0) return;
        _dir = lines[0].Trim();
        Directory.CreateDirectory(_dir);
        _session = DateTime.Now.ToString("yyyyMMdd-HHmmss");

        CombatManager combat = CombatManager.Instance;
        combat.CombatBegan += state => Safe(() =>
        {
            _fight++;
            _name = $"{_session}_f{_fight:00}_{state.Encounter?.Id.Entry ?? "unknown"}";
            Log.Info($"DeepSpire[dev]: recording fight {_name}");
        });
        combat.TurnStarted += state => Safe(() =>
        {
            if (state.CurrentSide == CombatSide.Player) Save($"{_name}_r{state.RoundNumber:00}.mcr");
        });

        // The game writes its own file when a fight ends or the run is left, and then stops recording.
        // Save the complete recording just before that.
        new Harmony("DeepSpire.Dev").Patch(
            AccessTools.Method(typeof(CombatReplayWriter), nameof(CombatReplayWriter.WriteReplay)),
            prefix: new HarmonyMethod(typeof(DevReplays), nameof(BeforeGameWrites)));

        // The game writes replays through Godot file access; check now that this works for our folder,
        // so a problem shows up at start-up and not after a fight has been played.
        string probe = Path.Combine(_dir, "write_probe.tmp").Replace('\\', '/');
        using (Godot.FileAccess? f = Godot.FileAccess.Open(probe, Godot.FileAccess.ModeFlags.Write)) f?.Store8(1);
        bool probeOk = File.Exists(probe);
        if (probeOk) File.Delete(probe);
        Log.Info($"DeepSpire[dev]: replay recording on, output {_dir}, write probe {(probeOk ? "ok" : "FAILED")}");
    }

    private static void BeforeGameWrites()
    {
        if (_busy || _name.Length == 0) return;
        Safe(() => Save($"{_name}_final.mcr"));
    }

    private static void Save(string file)
    {
        string path = Path.Combine(_dir, file);
        _busy = true;
        try
        {
            bool ok = PositionExport.TryWrite(path);
            Log.Info($"DeepSpire[dev]: replay {file}: {(ok ? new FileInfo(path).Length + " bytes" : "not written")}");
        }
        finally { _busy = false; }
    }

    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception e) { Log.Error($"DeepSpire[dev]: replay recording failed: {e}"); }
    }
}
#endif
