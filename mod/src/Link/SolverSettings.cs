using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace DeepSpire.Link;

/// <summary>
/// Makes sure the solver copy of the game loads our mod, and only our mod.
/// The game keeps its "mods allowed" switch and its per-mod on/off list in a settings file, one for a start through
/// Steam and another for a start without Steam. The solver is started without Steam, so it reads the second one,
/// which nobody has ever touched on a player's machine: there mods are off. This writes the mod part of that file
/// before every solver start: mods allowed, our mod on, every other installed mod off. Nothing else in the file is
/// changed, and the player's own (Steam) settings are not touched.
/// </summary>
internal static class SolverSettings
{
    private const string OurModId = "DeepSpire";        // the id in DeepSpire.json
    private const string ModSettingsKey = "mod_settings";

    public static void Prepare()
    {
        // the settings file a game started without Steam reads; the path comes from the game's own function
        string path = ProjectSettings.GlobalizePath(
            UserDataPathProvider.GetAccountScopedBasePath(SettingsSaveManager.settingsSaveFileName, PlatformType.None));

        ModSettings wanted = new() { PlayerAgreedToModLoading = true };
        bool foundOurs = false;
        foreach (Mod mod in ModManager.Mods)
        {
            string? id = mod.manifest?.id;
            if (id == null) continue;
            bool ours = id == OurModId;
            foundOurs |= ours;
            wanted.ModList.Add(new SettingsSaveMod(mod) { IsEnabled = ours });
        }
        if (!foundOurs) throw new InvalidOperationException($"mod id '{OurModId}' is not in the game's mod list");
        // written with the game's own serializer settings, so names and values are exactly what the game expects
        JsonNode wantedNode = JsonSerializer.SerializeToNode(wanted, typeof(ModSettings), JsonSerializationUtility.Options)!;

        JsonObject? root = null;
        if (File.Exists(path))
        {
            try { root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject; }
            catch (JsonException) { /* unreadable: replaced by a fresh file below */ }
        }
        // no usable file yet (the game was never started without Steam on this machine): the game's default settings
        root ??= (JsonObject)JsonNode.Parse(JsonSerializationUtility.ToJson(
            new SettingsSave { SchemaVersion = SaveManager.Instance.SettingsSave.SchemaVersion }))!;

        if (JsonNode.DeepEquals(root[ModSettingsKey], wantedNode))
        {
            Log.Info("DeepSpire: solver settings already in place");
            return;
        }
        root[ModSettingsKey] = wantedNode;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".deepspire.tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, overwrite: true);
        Log.Info($"DeepSpire: solver settings written ({wanted.ModList.Count} mods listed, only {OurModId} on): {path}");
    }
}
