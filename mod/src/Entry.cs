using System;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using DeepSpire.Game;
using DeepSpire.Link;
using DeepSpire.Localization;
using DeepSpire.Ui;

namespace DeepSpire;

/// <summary>The mod's entry point. The game calls Init once at start-up.</summary>
[ModInitializer("Init")]
public static class Entry
{
    public static void Init()
    {
        Log.Info("DeepSpire: loaded");
        // The game loads mods first and initializes its language system afterwards, so the modules cannot start here yet.
        // Instead: look once per frame whether the language system is ready; when it is, start, and stop running per frame.
        SceneTree tree = (SceneTree)Engine.GetMainLoop();
        tree.ProcessFrame += Boot;
    }

    private static void Boot()
    {
        if (LocManager.Instance == null) return;   // not ready yet, look again next frame

        SceneTree tree = (SceneTree)Engine.GetMainLoop();
        tree.ProcessFrame -= Boot;                 // from here on nothing of ours runs per frame

        try
        {
            if (SolverEndpoint.IsSolver)
            {
                // This copy of the game is the solver: windowless, started by the player's game. No UI, no combat watching here.
                SolverEndpoint.Start(tree);
                Log.Info("DeepSpire: started as the solver");
                return;
            }

            Lang.Start();            // language: follows the game's language
#if DEBUG
            Dev.DevPlayback.InstallForeignHook();   // must come before our own hooks, like a mod that is loaded before ours
#endif
            CombatWatcher.Start();   // listens to the game's combat events and drives the state machine
            Hud.Start(tree.Root);    // UI: follows the two state machines and the language
#if DEBUG
            if (Dev.DevReplayCheck.Requested)
            {
                // this copy of the game was started only to play one recording back; do not record or take screenshots in it, and start no solver
                Dev.DevReplayCheck.Start(tree);
                Log.Info("DeepSpire: started (replay check)");
                return;
            }
            if (Dev.DevDump.Requested)
            {
                // this copy of the game was started only to write a list; nothing else is started in it
                Dev.DevDump.Start(tree);
                Log.Info("DeepSpire: started (dump)");
                return;
            }
            Dev.DevShots.Start(tree);
            if (!Dev.DevPlayback.Requested) Dev.DevReplays.Start();   // a played-back fight is not one to collect
            Dev.DevQuit.Start(tree);
            Dev.DevPlayback.Start(tree);
#endif
            PositionSender.Start(tree);   // hands the fight in progress to the solver
            SolverLauncher.Start(tree);   // starts the solver and drives the solver state machine
            Log.Info("DeepSpire: started");
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire: start failed: {e}");
        }
    }
}
