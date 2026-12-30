using System;
using System.Collections.Generic;
using System.Text.Json;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;

namespace DeepSpire.Localization;

/// <summary>
/// The mod's own texts. They follow the game's language automatically.
/// Rule: if the resource pack has loc/&lt;game language&gt;.json it is used, otherwise English.
/// There are three files now (zhs, zht, eng); adding a language later means adding one file, no code change.
/// Code only uses keys, e.g. Lang.T("hud.status.waiting").
/// </summary>
public static class Lang
{
    public const string Fallback = "eng";
    private const string Dir = "res://DeepSpire/loc/";

    private static Dictionary<string, string> _texts = new();
    private static Dictionary<string, string> _fallbackTexts = new();

    /// <summary>The language of the texts we are showing (the game's language code, e.g. "zhs").</summary>
    public static string Current { get; private set; } = Fallback;

    /// <summary>The language changed (the player changed it in the game's settings).</summary>
    public static event Action? Changed;

    public static void Start()
    {
        _fallbackTexts = Load(Fallback);
        Select(LocManager.Instance.Language);
        LocManager.Instance.SubscribeToLocaleChange(OnGameLanguageChanged);
    }

    public static string T(string key)
    {
        if (_texts.TryGetValue(key, out string? text)) return text;
        if (_fallbackTexts.TryGetValue(key, out text)) return text;
        return key;   // a missing key shows up on screen as the key itself, easy to spot
    }

    public static string T(string key, params object[] args) => string.Format(T(key), args);

    private static void OnGameLanguageChanged()
    {
        try
        {
            Select(LocManager.Instance.Language);
            Changed?.Invoke();
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire: language change failed: {e}");
        }
    }

    private static void Select(string gameLanguage)
    {
        string language = Godot.FileAccess.FileExists(Dir + gameLanguage + ".json") ? gameLanguage : Fallback;
        _texts = language == Fallback ? _fallbackTexts : Load(language);
        Current = language;
        Log.Info($"DeepSpire: game language {gameLanguage}, using texts {language} ({_texts.Count} entries)");
    }

    private static Dictionary<string, string> Load(string language)
    {
        Dictionary<string, string> texts = new();
        string path = Dir + language + ".json";
        using Godot.FileAccess? file = Godot.FileAccess.Open(path, Godot.FileAccess.ModeFlags.Read);
        if (file == null)
        {
            Log.Error($"DeepSpire: cannot open {path}");
            return texts;
        }
        using JsonDocument doc = JsonDocument.Parse(file.GetAsText());
        foreach (JsonProperty entry in doc.RootElement.EnumerateObject())
            texts[entry.Name] = entry.Value.GetString() ?? "";
        return texts;
    }

#if DEBUG
    internal static void DevForce(string language)
    {
        Select(language);
        Changed?.Invoke();
    }
#endif
}
