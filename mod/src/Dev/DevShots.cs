#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using DeepSpire.Core;
using DeepSpire.Game;
using DeepSpire.Localization;
using DeepSpire.Ui;

namespace DeepSpire.Dev;

/// <summary>
/// Developer tool. Exists only in Debug builds; release builds do not contain this code.
/// Purpose: save a screenshot of every look of the UI for checking, without clicking through the game by hand.
/// Switch: put a dev_shots.txt in the mod folder; line 1 is the folder to save the screenshots to;
///         if line 2 is "quit", the game exits by itself when done. Without the file nothing happens.
/// Note: the combat here is faked (triggers are fired straight at the state machine); the game itself is not in a combat.
/// </summary>
internal static class DevShots
{
    private static readonly Queue<(int WaitMs, Action Act)> Steps = new();
    private static SceneTree _tree = null!;
    private static string _dir = "";
    private static ulong _due;

    public static void Start(SceneTree tree)
    {
        string modDir = Path.GetDirectoryName(typeof(DevShots).Assembly.Location) ?? "";
        string flag = Path.Combine(modDir, "dev_shots.txt");
        if (!File.Exists(flag)) return;

        string[] lines = File.ReadAllLines(flag);
        if (lines.Length == 0 || lines[0].Trim().Length == 0) return;
        _dir = lines[0].Trim();
        bool quit = lines.Length > 1 && lines[1].Trim() == "quit";
        Directory.CreateDirectory(_dir);
        _tree = tree;
        Log.Info($"DeepSpire[dev]: screenshot run, output {_dir}");

        string gameLanguage = LocManager.Instance.Language;
        Step(20000, () => Shot("1_waiting_game_language", full: true));
        Step(0, () => Lang.DevForce("eng"));
        Step(500, () => Shot("2_waiting_eng"));
        Step(0, () => Lang.DevForce("zht"));
        Step(500, () => Shot("3_waiting_zht"));
        Step(0, () => Lang.DevForce("zhs"));
        Step(500, () => Shot("4_waiting_zhs"));
        Step(0, () => { CombatWatcher.DevSetRound(3); StateMachine.Fire(Trigger.CombatBegan); });
        Step(120, () => Shot("5_opening_midway"));
        Step(900, () => Shot("6_combat_zhs", full: true));
        Step(0, () => SearchResult.Set(FakeResult(moves: 4, exhausted: false)));
        Step(400, () => Shot("6b_result_short_zhs"));
        Step(0, () => SearchResult.Set(FakeResult(moves: 14, exhausted: true)));
        Step(400, () => Shot("6c_result_long_zhs", full: true));
        Step(0, () => Lang.DevForce("zht"));
        Step(500, () => Shot("7_combat_zht"));
        Step(0, () => Lang.DevForce("eng"));
        Step(500, () => Shot("8_combat_eng"));
        Step(0, Hud.DevToggleCollapsed);
        Step(900, () => Shot("9_combat_collapsed_eng"));
        Step(0, Hud.DevToggleCollapsed);
        Step(0, () => StateMachine.Fire(Trigger.CombatEnded));
        Step(900, () => Shot("10_back_to_waiting_eng"));
        Step(0, () => Lang.DevForce(gameLanguage));
        Step(300, () => Log.Info("DeepSpire[dev]: screenshot run finished"));
        if (quit) Step(300, () => _tree.Quit());

        _due = Time.GetTicksMsec() + (ulong)Steps.Peek().WaitMs;
        tree.ProcessFrame += OnFrame;
    }

    /// <summary>A made-up search result, to see how the panel shows one.</summary>
    private static SearchResult FakeResult(int moves, bool exhausted)
    {
        SearchResult r = new()
        {
            Ends = LineEnd.Win, Exhausted = exhausted, Nodes = moves * 4321, HpNow = 60, HpEnd = 47, Score = 47, EndRound = 4,
        };
        for (int i = 0; i < moves; i++)
        {
            r.Line.Add((i % 5) switch
            {
                0 => new LineMove { Kind = "card", Id = "STRIKE_REGENT", Name = "Strike", Suffix = "+", TargetId = 1, TargetName = "Corpse Slug" },
                1 => new LineMove { Kind = "card", Id = "DEFEND_REGENT", Name = "Defend" },
                2 => new LineMove { Kind = "potion", Id = "FIRE_POTION", Name = "Fire Potion", TargetId = 1, TargetName = "Corpse Slug" },
                3 => new LineMove { Kind = "pick", Id = "FALLING_STAR", Name = "Falling Star" },
                _ => new LineMove { Kind = "end_turn" },
            });
        }
        return r;
    }

    private static void Step(int waitMs, Action act) => Steps.Enqueue((waitMs, act));

    private static void OnFrame()
    {
        if (Time.GetTicksMsec() < _due) return;
        (int _, Action act) = Steps.Dequeue();
        try { act(); }
        catch (Exception e) { Log.Error($"DeepSpire[dev]: step failed: {e}"); }

        if (Steps.Count == 0) { _tree.ProcessFrame -= OnFrame; return; }
        _due = Time.GetTicksMsec() + (ulong)Steps.Peek().WaitMs;
    }

    private static void Shot(string name, bool full = false)
    {
        Image image = _tree.Root.GetTexture().GetImage();
        int w = image.GetWidth(), h = image.GetHeight();
        if (full) image.SavePng(Path.Combine(_dir, name + "_full.png"));
        // the panel is in the top-right corner; crop that part so the details are easy to see
        Image crop = image.GetRegion(new Rect2I(w * 62 / 100, 0, w - w * 62 / 100, h * 42 / 100));
        crop.SavePng(Path.Combine(_dir, name + ".png"));
        Log.Info($"DeepSpire[dev]: shot {name} ({w}x{h}); {Hud.DevLayout()}");
    }
}
#endif
