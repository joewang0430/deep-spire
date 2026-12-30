using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using DeepSpire.Core;

namespace DeepSpire.Link;

/// <summary>
/// The player's side of the link: this code runs only in the player's game.
/// It starts the solver (the same game executable once more, without a window), waits for it to report that it has
/// finished loading, and keeps watching it. What it learns about the solver being there or gone goes into
/// SolverStateMachine as a trigger; every other message from the solver is passed on to PositionSender.
/// Send puts a message on its way to the solver.
/// The solver is only started while the computer has enough free memory for it (StartNeedsBytes). If it has not,
/// the state becomes Held, and the memory is looked at again every time a fight begins.
/// When the player's game closes, the solver is closed too.
/// No per-frame code: it only does something when the process or the pipe reports something, or Send is called.
/// </summary>
internal static class SolverLauncher
{
    private static double _readyTimeoutSeconds = 90;   // from starting the process to its "ready" message

    // Free memory the computer must have for the solver to be started: what the solver itself takes with a fight
    // loaded and no tree yet (measured: 0.6 GB at the main menu, up to 0.9 GB with a fight; 1 GB is taken here)
    // plus the 1 GB that is always left free (SearchControl.KeepFreeBytes).
    private static long _startNeedsBytes = 2048L << 20;
    private static bool _started;

    private static Process? _process;
    private static NamedPipeServerStream? _pipe;
    private static StreamWriter? _writer;              // null until the solver is ready, and again when it is gone
    private static readonly System.Collections.Generic.Queue<string> Outbox = new();
    private static bool _sending;
    private static bool _closing;                      // the player's game is shutting down: no more triggers

    public static void Start(SceneTree tree)
    {
        tree.Root.TreeExiting += Close;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Close();
#if DEBUG
        if (long.TryParse(MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("deepspire-dev-start-needs-mb"), out long mb) && mb > 0)
            _startNeedsBytes = mb << 20;
#endif
        StateMachine.Changed += (_, to) => { if (to == ModState.InCombat) StartIfMemoryAllows(); };
        StartIfMemoryAllows();
    }

    /// <summary>Starts the solver unless it was started already or the computer has too little free memory right now.</summary>
    private static void StartIfMemoryAllows()
    {
        if (_started || _closing) return;
        long available = Search.SearchControl.AvailableBytes();
        if (available >= 0 && available < _startNeedsBytes)
        {
            string why = $"{available >> 20} MB of memory available, {_startNeedsBytes >> 20} MB needed";
            if (SolverStateMachine.State == SolverState.Held) Log.Info($"DeepSpire: solver still not started: {why}");
            SolverStateMachine.Fire(SolverTrigger.HeldBack, why);
            return;
        }
        _started = true;
        Log.Info($"DeepSpire: starting the solver ({available >> 20} MB of memory available)");
        SolverStateMachine.Fire(SolverTrigger.Starting);
        _ = Run();
    }

    private static async Task Run()
    {
        Stopwatch clock = Stopwatch.StartNew();
        string failure;
        try
        {
#if DEBUG
            if (double.TryParse(MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("deepspire-dev-solver-timeout"),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double t) && t > 0)
                _readyTimeoutSeconds = t;
            // lets a test change the solver's settings file after this game has started and before the solver is prepared
            if (double.TryParse(MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("deepspire-dev-solver-delay"),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double delay) && delay > 0)
                await Task.Delay(TimeSpan.FromSeconds(delay));
#endif
            SolverSettings.Prepare();
            string pipeName = $"deepspire-{System.Environment.ProcessId}";
            _pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _process = Launch(pipeName);
            Log.Info($"DeepSpire: solver process started, pid {_process.Id}, pipe {pipeName}");

            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(_readyTimeoutSeconds));
            Task exited = _process.WaitForExitAsync();

            Task connected = _pipe.WaitForConnectionAsync(timeout.Token);
            if (await Task.WhenAny(connected, exited) == exited) throw new SolverLost("the solver process ended while starting");
            await connected;

            using StreamReader reader = new(_pipe);
            Task<string?> first = reader.ReadLineAsync(timeout.Token).AsTask();
            if (await Task.WhenAny(first, exited) == exited) throw new SolverLost("the solver process ended while loading");
            string? message = await first;
            if (message != LinkProtocol.Ready) throw new SolverLost($"unexpected first message from the solver: '{message ?? "(connection closed)"}'");

            Log.Info($"DeepSpire: solver ready after {clock.Elapsed.TotalSeconds:F1} s");
            _writer = new StreamWriter(_pipe) { AutoFlush = true };
            SolverStateMachine.Fire(SolverTrigger.BecameReady);

            // ReadLine returns null when the solver is gone.
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                try { PositionSender.OnMessage(line); }
                catch (Exception e) { Log.Error($"DeepSpire: handling a message from the solver failed: {e}"); }
            }
            failure = "the connection to the solver closed";
        }
        catch (OperationCanceledException)
        {
            failure = $"the solver was not ready within {_readyTimeoutSeconds:F0} s";
        }
        catch (SolverLost e)
        {
            failure = e.Message;
        }
        catch (Exception e)
        {
            failure = "solver link error: " + e.Message;
            Log.Error($"DeepSpire: {e}");
        }

        if (_closing) return;
        SolverStateMachine.Fire(SolverTrigger.Lost, failure);
        Shutdown();
    }

    /// <summary>
    /// Sends one message to the solver. Returns at once; messages go out in the order of the calls.
    /// Does nothing if the solver is not there (the state machine already says so).
    /// </summary>
    public static void Send(string line)
    {
        if (_writer == null) return;
        Outbox.Enqueue(line);
        if (!_sending) _ = SendAll();
    }

    private static async Task SendAll()
    {
        _sending = true;
        try
        {
            while (Outbox.TryDequeue(out string? line))
            {
                StreamWriter? writer = _writer;
                if (writer == null) break;
                await writer.WriteLineAsync(line);
            }
        }
        catch (Exception e)
        {
            // the pipe broke: the reading side notices the same thing and reports the solver as lost
            if (!_closing) Log.Error($"DeepSpire: sending to the solver failed: {e.Message}");
        }
        finally
        {
            Outbox.Clear();
            _sending = false;
        }
    }

    /// <summary>Starts the game's own executable a second time, windowless, told to be the solver.</summary>
    private static Process Launch(string pipeName)
    {
        string exe = OS.GetExecutablePath();
        ProcessStartInfo info = new(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("--headless");           // engine switch: no window, no rendering
        info.ArgumentList.Add("--force-steam=off");    // the game's own switch: run without Steam (Steam allows one copy per account)
        info.ArgumentList.Add("--log-file");           // its own log file, next to the game's
        string log = Path.Combine(OS.GetUserDataDir(), "logs", "deepspire-solver.log");
#if DEBUG
        // lets several test runs go on at the same time without writing into each other's solver log
        log = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("deepspire-dev-solver-log") ?? log;
#endif
        info.ArgumentList.Add(log);
        info.ArgumentList.Add("--" + LinkProtocol.SolverArg);
        info.ArgumentList.Add($"--{LinkProtocol.PipeArg}={pipeName}");
#if DEBUG
        string? extra = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("deepspire-dev-solver-args");
        if (!string.IsNullOrEmpty(extra)) foreach (string a in extra.Split(new[] { ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)) info.ArgumentList.Add(a);
#endif
        info.Environment[LinkProtocol.SolverEnv] = "1";
        return Process.Start(info) ?? throw new SolverLost("the solver process could not be started");
    }

    /// <summary>The player's game is closing.</summary>
    private static void Close()
    {
        if (_closing) return;
        _closing = true;
        Shutdown();
    }

    /// <summary>Closes the pipe (the solver quits by itself when it sees that) and ends the process if it is still there.</summary>
    private static void Shutdown()
    {
        _writer = null;
        try { _pipe?.Dispose(); } catch { /* already closed */ }
        _pipe = null;
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill();
                Log.Info($"DeepSpire: solver process {_process.Id} ended");
            }
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire: could not end the solver process: {e.Message}");
        }
    }

    private sealed class SolverLost : Exception
    {
        public SolverLost(string message) : base(message) { }
    }
}
