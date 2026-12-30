using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;

namespace DeepSpire.Game;

/// <summary>
/// The current position, in the form the solver takes it: the game's own combat replay.
/// The game records one for every room: the run as it was when the room was entered, plus every input since then
/// (card plays, potion uses, end turn, card choices). Replaying those inputs from that start rebuilds the position.
/// </summary>
public static class PositionExport
{
    // the recording the game's writer is filling; the game only offers "write it to a file"
    private static readonly FieldInfo? ReplayField = AccessTools.Field(typeof(CombatReplayWriter), "_replay");
    private static readonly PacketWriter Writer = new();

    /// <summary>The recording the game is filling right now, or null if it is not recording (no run, or recording switched off).</summary>
    private static CombatReplay? Current()
    {
        CombatReplayWriter? writer = RunManager.Instance.CombatReplayWriter;
        if (writer == null || !writer.IsEnabled || !writer.IsRecordingReplay) return null;
        return ReplayField?.GetValue(writer) as CombatReplay;
    }

    /// <summary>
    /// How much the game has recorded of the current fight. The pair only ever grows during a fight, so two equal
    /// pairs mean nothing happened in between. Returns false if the game is not recording.
    /// </summary>
    public static bool TryGetProgress(out int inputs, out int checksums)
    {
        CombatReplay? replay = Current();
        inputs = replay?.events.Count ?? 0;
        checksums = replay?.checksumData.Count ?? 0;
        return replay != null;
    }

    /// <summary>
    /// The recording of the fight so far, as the bytes the game itself would put into a replay file (same conversion,
    /// including the game's replacing of player ids by stand-in numbers). The game keeps recording.
    /// Returns null if the game is not recording.
    /// </summary>
    public static byte[]? TryGetBytes()
    {
        CombatReplay? replay = Current();
        if (replay == null) return null;
        Writer.Reset();
        Writer.Write(replay.Anonymized());
        return Writer.Buffer.AsSpan(0, Writer.BytePosition).ToArray();
    }

    /// <summary>
    /// Writes the replay of the fight so far to a file; the game keeps recording.
    /// Returns false if the game is not recording or the file did not appear.
    /// </summary>
    public static bool TryWrite(string path)
    {
        CombatReplayWriter? writer = RunManager.Instance.CombatReplayWriter;
        if (writer == null || !writer.IsEnabled || !writer.IsRecordingReplay) return false;

        // the game's writer cuts the folder off at the last '/', so it needs forward slashes
        writer.WriteReplay(path.Replace('\\', '/'), stopRecording: false);
        return File.Exists(path);
    }
}
