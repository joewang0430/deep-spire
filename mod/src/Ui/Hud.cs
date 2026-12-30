using System;
using Godot;
using System.Globalization;
using System.Text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using DeepSpire.Core;
using DeepSpire.Game;
using DeepSpire.Localization;

namespace DeepSpire.Ui;

/// <summary>
/// The panel on the screen.
/// How it looks (layout, colours, corner radius, spacing) lives entirely in the resource pack: pack/DeepSpire/ui/hud.tscn and theme.tres,
/// editable in the editor. This class does only three things: fills in texts, follows the state machine, handles clicks.
/// No per-frame code: it only does something when the state, the round or the language changed, or when it was clicked.
/// </summary>
public sealed class Hud
{
    private const string ScenePath = "res://DeepSpire/ui/hud.tscn";
    private const string None = "—";   // nothing to show yet
    private const int LineMovesShown = 10;   // the best line is shown up to this many moves; the rest is only counted

    private static readonly Color DotWaiting = new(0.45f, 0.49f, 0.57f);
    private static readonly Color DotInCombat = new(0.96f, 0.78f, 0.42f);
    private static readonly Color DotSolverFailed = new(0.86f, 0.36f, 0.33f);
    private static readonly Color ValueEmpty = new(1, 1, 1, 0.35f);   // tiles that have no number yet are dimmed

    // these text styles in theme.tres use the bold font
    private static readonly string[] BoldTypes = { "HudTitle", "HudStatValue", "HudSection" };

    private static Hud? _instance;

    private readonly CanvasLayer _layer;
    private readonly Theme _theme;
    private readonly PanelContainer _header;
    private readonly Control _bodyClip;
    private readonly Control _body;
    private readonly Panel _dot;
    private readonly Label _status;
    private readonly Control _chevronBox;
    private readonly TextureRect _chevron;   // lives inside _chevronBox: a container resets the rotation of its direct children on every re-layout

    private bool _collapsed;   // the player collapsed the panel during a combat
    private Tween? _tween;

    public static void Start(Window root)
    {
        if (_instance != null) return;
        if (!ResourceLoader.Exists(ScenePath))
        {
            Log.Error($"DeepSpire: {ScenePath} not found. Is DeepSpire.pck in the mod folder?");
            return;
        }
        PackedScene scene = ResourceLoader.Load<PackedScene>(ScenePath);
        _instance = new Hud(scene.Instantiate<CanvasLayer>());
        root.AddChild(_instance._layer);
        Log.Info("DeepSpire: HUD created");
    }

    private Hud(CanvasLayer layer)
    {
        _layer = layer;
        _theme = layer.GetNode<Control>("Screen").Theme;
        _header = layer.GetNode<PanelContainer>("%Header");
        _bodyClip = layer.GetNode<Control>("%BodyClip");
        _body = layer.GetNode<Control>("%Body");
        _dot = layer.GetNode<Panel>("%Dot");
        _status = layer.GetNode<Label>("%Status");
        _chevronBox = layer.GetNode<Control>("%ChevronBox");
        _chevron = layer.GetNode<TextureRect>("%Chevron");

        _header.GuiInput += OnHeaderInput;
        _header.MouseEntered += () => SetHeaderHover(true);
        _header.MouseExited += () => SetHeaderHover(false);

        // These notifications may come from inside the game's combat logic. The UI work is deferred to the end of this frame,
        // so the UI is never touched in the middle of game logic, and a UI error cannot affect game logic.
        StateMachine.Changed += (_, _) => Later(() => Refresh(animate: true));
        SolverStateMachine.Changed += (_, _) => Later(() => Refresh(animate: false));   // texts and the dot only, nothing opens or closes
        CombatWatcher.RoundChanged += () => Later(RefreshStatus);
        SearchResult.Changed += () => Later(() => Refresh(animate: false));
        Lang.Changed += () => Later(RefreshLanguage);

        RefreshLanguage();
    }

    // ---- refresh ----

    /// <summary>The language changed: swap fonts and all texts, then lay out again for the current state (text widths changed).</summary>
    private void RefreshLanguage()
    {
        (Font? regular, Font? bold) = Fonts.For(Lang.Current);
        _theme.DefaultFont = regular;
        foreach (string type in BoldTypes)
        {
            if (bold != null) _theme.SetFont("font", type, bold);
            else if (_theme.HasFont("font", type)) _theme.ClearFont("font", type);
        }

        SetText("%ResultCaption", Lang.T("hud.stat.result"));
        SetText("%HpLostCaption", Lang.T("hud.stat.hp_lost"));
        SetText("%SearchedCaption", Lang.T("hud.stat.searched"));
        SetText("%RouteTitle", Lang.T("hud.route.title"));

        Refresh(animate: false);
    }

    /// <summary>Lays out the UI for the current states of the two state machines.</summary>
    private void Refresh(bool animate)
    {
        bool inCombat = StateMachine.State == ModState.InCombat;
        RefreshStatus();
        _dot.SelfModulate = SolverStateMachine.State == SolverState.Failed ? DotSolverFailed : inCombat ? DotInCombat : DotWaiting;
        _chevronBox.Visible = inCombat;
        // While waiting the panel does not catch the mouse (a click on it goes to the game underneath); in combat the header is clickable
        _header.MouseFilter = inCombat ? Control.MouseFilterEnum.Stop : Control.MouseFilterEnum.Ignore;
        if (!inCombat) SetHeaderHover(false);
        SetBodyOpen(inCombat && !_collapsed, animate);
    }

    /// <summary>
    /// The texts that depend on the states.
    /// Header: in a combat it shows the round; outside a combat it shows the solver while that is loading or has failed, otherwise "waiting".
    /// Lower part (only visible in a combat): the three tiles and the line under "best line" show the newest search
    /// result; while there is none, the tiles are empty and that line shows how the solver is doing (loading, syncing
    /// with the fight, synced, ...).
    /// </summary>
    private void RefreshStatus()
    {
        string solver = SolverStateMachine.State switch
        {
            SolverState.Held => Lang.T("hud.solver.held"),
            SolverState.Loading => Lang.T("hud.solver.loading"),
            SolverState.Failed => Lang.T("hud.solver.failed"),
            SolverState.Syncing => Lang.T("hud.solver.syncing"),
            SolverState.Synced => Lang.T("hud.solver.synced"),
            SolverState.OutOfSync => Lang.T("hud.solver.out_of_sync"),
            _ => Lang.T("hud.solver.ready"),
        };
        _status.Text = StateMachine.State == ModState.InCombat ? Lang.T("hud.status.combat", CombatWatcher.Round)
            : SolverStateMachine.State is SolverState.Loading or SolverState.Failed or SolverState.Held ? solver
            : Lang.T("hud.status.waiting");
        SearchResult? result = StateMachine.State == ModState.InCombat ? SearchResult.Current : null;
        SetValue("%ResultValue", result == null ? null : result.Ends switch
        {
            LineEnd.Win => Lang.T("hud.result.win"),
            LineEnd.Loss => Lang.T("hud.result.loss"),
            _ => Lang.T("hud.result.open"),
        });
        SetValue("%HpLostValue", result?.HpEnd == null ? null : (result.HpNow - result.HpEnd.Value).ToString(CultureInfo.InvariantCulture));
        SetValue("%SearchedValue", result?.Nodes.ToString("N0", CultureInfo.InvariantCulture));
        string hint = result == null ? solver : RouteText(result);
        SetText("%RouteHint", hint);
#if DEBUG
        string shown = $"header '{_status.Text}', route hint '{hint.Replace("\n", " | ")}'";
        if (shown != _devLastShown) Log.Info("DeepSpire[dev]: hud texts: " + (_devLastShown = shown));
#endif
    }

    /// <summary>The best line as text, one move per row, followed by a row saying why the search is not running (if it is not).</summary>
    private static string RouteText(SearchResult result)
    {
        StringBuilder text = new();
        for (int i = 0; i < result.Line.Count && i < LineMovesShown; i++)
        {
            if (i > 0) text.Append('\n');
            text.Append(i + 1).Append(". ").Append(MoveText(result.Line[i]));
        }
        if (result.Line.Count > LineMovesShown) text.Append('\n').Append(Lang.T("hud.route.more", result.Line.Count - LineMovesShown));
        string state = result.Exhausted ? Lang.T("hud.search.exhausted")
            : result.Paused == "tree" ? Lang.T("hud.search.paused_tree")
            : result.Paused == "memory" ? Lang.T("hud.search.paused_memory")
            : "";
        if (state.Length > 0)
        {
            if (text.Length > 0) text.Append('\n');
            text.Append(state);
        }
        return text.ToString();
    }

    /// <summary>One move in the player's language. Names come from this game's own texts; the solver's wording is only the fallback.</summary>
    private static string MoveText(LineMove move)
    {
        // the target as this game names it now; a creature that is not in the fight yet keeps the solver's name
        string target = move.TargetId == null ? ""
            : CombatManager.Instance.DebugOnlyGetState()?.GetCreature(move.TargetId)?.Name ?? move.TargetName;
        switch (move.Kind)
        {
            case "card":
            {
                string name = GameName("cards", move) + move.Suffix;
                return target.Length > 0 ? Lang.T("hud.move.at", name, target) : name;
            }
            case "potion":
            {
                string name = Lang.T("hud.move.potion", GameName("potions", move));
                return target.Length > 0 ? Lang.T("hud.move.at", name, target) : name;
            }
            case "pick": return Lang.T("hud.move.pick", GameName("cards", move) + move.Suffix);
            case "confirm": return Lang.T("hud.move.confirm");
            case "end_turn": return Lang.T("hud.move.end_turn");
            default: return "?";
        }
    }

    private static string GameName(string table, LineMove move) =>
        LocString.GetIfExists(table, move.Id + ".title")?.GetFormattedText() ?? move.Name;

    /// <summary>Opens or closes the lower part. _bodyClip is a window that clips its content; changing its size is the open/close.</summary>
    private void SetBodyOpen(bool open, bool animate)
    {
        Vector2 size = open ? _body.GetCombinedMinimumSize() : Vector2.Zero;
        float alpha = open ? 1f : 0f;
        float chevronAngle = open ? Mathf.Pi : 0f;   // the arrow points up when open

        _tween?.Kill();
        _tween = null;
        if (!animate)
        {
            _bodyClip.CustomMinimumSize = size;
            _body.Modulate = new Color(1, 1, 1, alpha);
            _chevron.Rotation = chevronAngle;
            return;
        }
        _tween = _layer.CreateTween().SetParallel(true)
            .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
        _tween.TweenProperty(_bodyClip, "custom_minimum_size", size, 0.28);
        _tween.TweenProperty(_body, "modulate:a", alpha, open ? 0.32 : 0.16);
        _tween.TweenProperty(_chevron, "rotation", chevronAngle, 0.28);
    }

    // ---- clicks ----

    private void OnHeaderInput(InputEvent e)
    {
        if (StateMachine.State != ModState.InCombat) return;
        if (e is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left }) return;
        _collapsed = !_collapsed;
        _header.AcceptEvent();
        Refresh(animate: true);
    }

    private void SetHeaderHover(bool hover)
    {
        bool lit = hover && StateMachine.State == ModState.InCombat;
        _header.ThemeTypeVariation = lit ? "HudHeaderHover" : "HudHeader";
    }

    // ---- helpers ----

    private void SetText(string node, string text) => _layer.GetNode<Label>(node).Text = text;

    /// <summary>A number tile. A null value means there is no number yet: a dim dash is shown.</summary>
    private void SetValue(string node, string? value)
    {
        Label label = _layer.GetNode<Label>(node);
        label.Text = value ?? None;
        label.Modulate = value == null ? ValueEmpty : Colors.White;
    }

    private static void Later(Action action)
    {
        Callable.From(() =>
        {
            try { action(); }
            catch (Exception e) { Log.Error($"DeepSpire: HUD update failed: {e}"); }
        }).CallDeferred();
    }

#if DEBUG
    private string _devLastShown = "";

    internal static void DevToggleCollapsed()
    {
        if (_instance == null) return;
        _instance._collapsed = !_instance._collapsed;
        _instance.Refresh(animate: true);
    }

    internal static string DevLayout()
    {
        if (_instance == null) return "no hud";
        Control panel = _instance._layer.GetNode<Control>("%Panel");
        Window root = _instance._layer.GetTree().Root;
        return $"panel {panel.GetGlobalRect()}, visible rect {root.GetVisibleRect()}, window {root.Size}, " +
               $"content scale {root.ContentScaleSize} mode {root.ContentScaleMode} aspect {root.ContentScaleAspect}";
    }
#endif
}
