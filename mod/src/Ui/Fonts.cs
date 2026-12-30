using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace DeepSpire.Ui;

/// <summary>Borrows the game's own fonts, so our text is set in the same typefaces as the game's.</summary>
internal static class Fonts
{
    // the game's English font (Latin letters)
    private const string LatinRegular = "res://themes/kreon_regular_shared.tres";
    private const string LatinBold = "res://themes/kreon_bold_shared.tres";

    // Chinese body text: the game's default is a monospaced sans-serif, which clashes with the serif used for bold in the same panel and leaves wide gaps around digits.
    // So body text uses the medium weight of that same serif family, making one set with the bold.
    private static readonly Dictionary<string, string> PreferredRegular = new()
    {
        ["zhs"] = "res://themes/fonts/zhs/source_han_serif_sc_medium_shared.tres",
        ["zht"] = "res://themes/fonts/zht/source_han_serif_tc_medium_shared.tres",
    };

    /// <summary>
    /// Returns (body font, bold font) for the language of the texts we show.
    /// Any font that cannot be loaded is null; the UI then falls back to the game's default font instead of failing.
    /// </summary>
    public static (Font? Regular, Font? Bold) For(string language)
    {
        // Chinese, Japanese etc.: the game has its own font table for these
        if (FontManager.NeedsFontSubstitution(language))
        {
            Font? regular = PreferredRegular.TryGetValue(language, out string? path) ? Load(path) : null;
            return (regular ?? FontManager.GetSubstituteFont(language, FontType.Regular),
                    FontManager.GetSubstituteFont(language, FontType.Bold));
        }
        return (Load(LatinRegular), Load(LatinBold));
    }

    private static Font? Load(string path) =>
        ResourceLoader.Exists(path) ? ResourceLoader.Load<Font>(path) : null;
}
