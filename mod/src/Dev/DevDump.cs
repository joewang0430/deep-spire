#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using DeepSpire.Search;

namespace DeepSpire.Dev;

/// <summary>
/// Developer tool. Exists only in Debug builds.
/// Purpose: write a list of every potion of this game version (id, rarity, when it can be used, target, name and
/// description in Chinese and English, and the value the scoring table gives it), for reviewing the value table.
/// Switch: start the game with --deepspire-dev-dump-potions=FILE.json. The process writes the file and quits.
/// </summary>
internal static class DevDump
{
    public static bool Requested => CommandLineHelper.HasArg("deepspire-dev-dump-potions");

    public static void Start(SceneTree tree)
    {
        string? file = CommandLineHelper.GetValue("deepspire-dev-dump-potions");
        if (string.IsNullOrEmpty(file)) return;
        _ = Run(tree, file);
    }

    private static async Task Run(SceneTree tree, string file)
    {
        try
        {
            while (NGame.Instance?.MainMenu == null) await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            Scoring.Load();
            List<PotionModel> potions = ModelDb.AllPotions.OrderBy(p => p.Rarity).ThenBy(p => p.Id.Entry).ToList();
            Dictionary<string, Dictionary<string, object?>> rows = new();
            foreach (PotionModel p in potions)
            {
                rows[p.Id.Entry] = new Dictionary<string, object?>
                {
                    ["id"] = p.Id.Entry,
                    ["rarity"] = p.Rarity.ToString(),
                    ["usage"] = p.Usage.ToString(),
                    ["target"] = p.TargetType.ToString(),
                    ["value_at_max_hp_80"] = Scoring.PotionValue(p, 80),
                };
            }
            string before = LocManager.Instance.Language;
            foreach (string language in new[] { "zhs", "eng" })
            {
                LocManager.Instance.SetLanguage(language);
                foreach (PotionModel p in potions)
                {
                    rows[p.Id.Entry]["name_" + language] = Text(() => p.Title.GetFormattedText());
                    rows[p.Id.Entry]["text_" + language] = Text(() => p.DynamicDescription.GetFormattedText());
                }
            }
            LocManager.Instance.SetLanguage(before);
            File.WriteAllText(file, JsonSerializer.Serialize(rows.Values.ToList(), new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
            Log.Info($"DeepSpire[dev]: {rows.Count} potions written to {file}");
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire[dev]: potion dump failed: {e}");
        }
        tree.Quit();
    }

    /// <summary>A game text without its colour and icon tags, on one line.</summary>
    private static string Text(Func<string> read)
    {
        try { return Regex.Replace(read(), @"\[[^\]]*\]", "").Replace("\n", " ").Trim(); }
        catch (Exception e) { return "(" + e.GetType().Name + ")"; }
    }
}
#endif
