#if DEBUG
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;

namespace DeepSpire.Dev;

/// <summary>
/// Developer tool. Exists only in Debug builds.
/// Purpose: let an automatic test run end the way a player ends the game (a normal quit, not a kill).
/// Switch: start the game with --deepspire-dev-quit-after=SECONDS.
/// </summary>
internal static class DevQuit
{
    public static void Start(SceneTree tree)
    {
        if (!double.TryParse(CommandLineHelper.GetValue("deepspire-dev-quit-after"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double seconds) || seconds <= 0) return;
        Log.Info($"DeepSpire[dev]: will quit after {seconds} s");
        tree.CreateTimer(seconds).Timeout += () =>
        {
            Log.Info("DeepSpire[dev]: quitting now");
            tree.Quit();
        };
    }
}
#endif
