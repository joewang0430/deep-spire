using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using DeepSpire.Core;
using DeepSpire.Search;
using DeepSpire.Solver;

namespace DeepSpire.Link;

/// <summary>
/// The solver's side of the link: this code runs only in the second, windowless copy of the game.
/// It connects to the player's game, reports when the game here has finished loading, and then does what the
/// player's game asks for, one message at a time: stand at a position, or drop the fight. While it stands at a
/// position and no message is waiting, it searches that position (SearchControl) and sends what it has found.
/// It makes this copy quit as soon as the connection is gone (the player's game was closed or crashed), so it is
/// never left behind.
/// </summary>
internal static class SolverEndpoint
{
    private const double SyncTimeoutSeconds = 60;
    // Frames per second while there is nothing to do. A message from the player's game is only noticed at the next
    // frame, so this is also the longest wait before work on it starts: 1/10 s without a fight (the next message is a
    // whole fight to load, which takes seconds anyway), 1/60 s while a fight is loaded (the next message is one more
    // card, which takes a few milliseconds).
    private const int IdleFps = 10;
    private const int IdleFpsInFight = 60;
    // The search runs in slices of this length; between two slices the engine gets one frame. A waiting message
    // ends a slice at once, so this is not a waiting time for the player.
    private const double SliceMilliseconds = 100;

    private static SceneTree _tree = null!;
    private static StreamWriter _writer = null!;
    private static readonly List<string> Inbox = new();   // messages received and not handled yet
    private static bool _working;

    /// <summary>True in the copy that was started as the solver.</summary>
    public static bool IsSolver =>
        CommandLineHelper.HasArg(LinkProtocol.SolverArg) || System.Environment.GetEnvironmentVariable(LinkProtocol.SolverEnv) != null;

    public static void Start(SceneTree tree)
    {
        _tree = tree;
        Mute();
        FightMirror.Init(tree);
        SearchControl.Init();
        _ = Run();
    }

    /// <summary>
    /// The windowless mode switches off the engine's own sound output, but the game plays its sound through a separate
    /// audio library that is not affected. So the volume is set to zero here, in this copy's memory only.
    /// The settings value is changed too because the game re-applies it now and then (e.g. on a focus change).
    /// </summary>
    private static void Mute()
    {
        try
        {
            SaveManager.Instance.SettingsSave.VolumeMaster = 0f;
            NGame.Instance?.AudioManager?.SetMasterVol(0f);
            Log.Info("DeepSpire[solver]: sound muted");
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire[solver]: could not mute: {e}");
        }
    }

    private static async Task Run()
    {
        string pipeName = CommandLineHelper.GetValue(LinkProtocol.PipeArg) ?? "";
        try
        {
            if (pipeName.Length == 0) throw new InvalidOperationException("no pipe name on the command line");
            using NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(30000);
            using StreamReader reader = new(pipe);
            _writer = new StreamWriter(pipe) { AutoFlush = true };
            Log.Info($"DeepSpire[solver]: connected to the player's game on pipe {pipeName}");

            while (NGame.Instance?.MainMenu == null) await NextFrame();
            Mute();   // the game applied its saved volume while starting up
            // the game's own speed setting that skips its animation waits; set in this copy's memory only
            SaveManager.Instance.PrefsSave.FastMode = FastModeType.Instant;
            SetWorking(false);
            await _writer.WriteLineAsync(LinkProtocol.Ready);
            Log.Info("DeepSpire[solver]: ready");

            // ReadLine returns null when the other end is gone.
            string? line;
            while ((line = await reader.ReadLineAsync()) != null) Receive(line);
            Log.Info("DeepSpire[solver]: the player's game is gone, quitting");
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire[solver]: link failed, quitting: {e}");
        }
        _tree.Quit();
    }

    /// <summary>Puts a message in line and makes sure the line is being worked on.</summary>
    private static void Receive(string line)
    {
        // Only the newest position matters: one that is still waiting is replaced, not handled first.
        if (IsPosition(line) && Inbox.Count > 0 && IsPosition(Inbox[^1])) Inbox[^1] = line;
        else Inbox.Add(line);
        if (!_working) _ = Work();
    }

    private static bool IsPosition(string line) => line.StartsWith(LinkProtocol.Position + " ", StringComparison.Ordinal);

    /// <summary>
    /// Handles the waiting messages in order, one at a time (handling one can take many frames). With no message
    /// waiting it searches the position it stands at, slice by slice, until there is nothing left to search.
    /// </summary>
    private static async Task Work()
    {
        _working = true;
        SetWorking(true);
        try
        {
            while (true)
            {
                if (Inbox.Count > 0)
                {
                    string line = Inbox[0];
                    Inbox.RemoveAt(0);
                    SetWorking(true);
                    try { await Handle(line); }
                    catch (Exception e) { Log.Error($"DeepSpire[solver]: message '{Head(line)}' failed: {e}"); }
                    continue;
                }
                if (SearchControl.CanSearch || SearchControl.ReportWaiting)
                {
                    SetWorking(true);
                    await Send(SearchControl.RunSlice(SliceMilliseconds, () => Inbox.Count > 0));
                    await NextFrame();
                    continue;
                }
                if (SearchControl.WaitingForMemory)
                {
                    // paused because the computer is short of memory: idle, and let RunSlice look again now and then
                    SetWorking(false);
                    for (int i = 0; i < 30 && Inbox.Count == 0; i++) await NextFrame();
                    if (Inbox.Count == 0) await Send(SearchControl.RunSlice(SliceMilliseconds, () => Inbox.Count > 0));
                    continue;
                }
                break;
            }
        }
        finally
        {
            _working = false;
            SetWorking(false);
        }
    }

    private static async Task Send(SearchResult? result)
    {
        if (result == null) return;
        await _writer.WriteLineAsync($"{LinkProtocol.Result} {result.Position} {result.Encode()}");
    }

    private static async Task Handle(string line)
    {
        string[] parts = line.Split(' ', 3);
        switch (parts[0])
        {
            case LinkProtocol.Position when parts.Length == 3:
            {
                string number = parts[1];
                SearchControl.End();   // the game is about to move on from the position that was searched
                FightMirror.Result r;
                try { r = await FightMirror.Sync(Convert.FromBase64String(parts[2]), SyncTimeoutSeconds); }
                catch (FormatException) { r = new FightMirror.Result { Error = "the recording did not arrive whole" }; }
                if (!r.Ok || r.Rebuilt) SearchControl.Drop();   // another fight, or this one from its start: the old tree is of no use
                string info = string.Create(CultureInfo.InvariantCulture,
                    $"{(r.Rebuilt ? "loaded from the start" : "continued")}, inputs {r.InputsFed} new of {r.InputsTotal}, " +
                    $"checksums {r.ChecksumsMatched}/{r.ChecksumsTotal}, {r.Seconds * 1000:F0} ms");
                if (r.Ok)
                {
                    Log.Info($"DeepSpire[solver]: position {number} synced: {info}");
                    await _writer.WriteLineAsync($"{LinkProtocol.Synced} {number} {info}");
                    // a newer position already waiting makes this one not worth a search
                    if (Inbox.Count == 0 && int.TryParse(number, out int n)) SearchControl.Begin(n, r.PlayerActionsFed, r.ChoicesFed);
                    else SearchControl.Passed(r.PlayerActionsFed, r.ChoicesFed);
                }
                else
                {
                    Log.Error($"DeepSpire[solver]: position {number} failed ({info}): {r.Error}");
                    await _writer.WriteLineAsync($"{LinkProtocol.SyncFailed} {number} {FirstLine(r.Error)}");
                }
                break;
            }
            case LinkProtocol.FightOver:
                SearchControl.Drop();
                await FightMirror.Close();
                Log.Info("DeepSpire[solver]: fight dropped");
                break;
            default:
                Log.Error($"DeepSpire[solver]: unknown message '{Head(line)}'");
                break;
        }
    }

    /// <summary>
    /// With nothing to do, this copy runs few frames per second, so it uses next to no processor time.
    /// While it works it runs as fast as it can.
    /// </summary>
    private static void SetWorking(bool working) => Engine.MaxFps = working ? 0 : FightMirror.Loaded ? IdleFpsInFight : IdleFps;

    private static string Head(string line) => line.Length <= 40 ? line : line[..40] + "…";

    private static string FirstLine(string text)
    {
        int end = text.IndexOfAny(new[] { '\r', '\n' });
        return end < 0 ? text : text[..end];
    }

    private static async Task NextFrame() => await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
}
