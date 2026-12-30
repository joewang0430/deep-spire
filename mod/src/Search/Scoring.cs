using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using DeepSpire.Solver;

namespace DeepSpire.Search;

/// <summary>
/// What the score of a position is computed from, read off the game's state. Everything is a sum over all players
/// of the fight (one player in single-player).
/// </summary>
public struct Facts
{
    public int Hp, MaxHp, Gold;
    public double PotionValue;   // table values of the potions held
    public double RewardValue;   // table values of the extra rewards attached to the room (e.g. the card reward of The Hunt)
    public double DeckValue;     // table values of what deck cards have permanently grown by (e.g. Genetic Algorithm's block)
    public int EnemyHp;          // hit points left on the enemies that are alive
    public int EnemyMaxHp;       // maximum hit points of all enemies in the fight
    public int Round;
}

/// <summary>How a line ended. Compare tells which of two is better.</summary>
public readonly struct Outcome
{
    public readonly bool Won;
    public readonly double Score;    // in hit points: hit points left + what is still held and was gained, by the value table
    public readonly int Hp;          // hit points left
    public readonly int EnemyHp;     // hit points left on the enemies (0 for a win)
    public readonly int Round;       // the round the fight ended in
    public readonly int Actions;     // cards, potions and end-turns from the first position of the tree to the end

    public Outcome(bool won, double score, int hp, int enemyHp, int round, int actions)
    {
        Won = won; Score = score; Hp = hp; EnemyHp = enemyHp; Round = round; Actions = actions;
    }

    /// <summary>
    /// Positive if a is better than b.
    /// A win beats a loss.
    /// Two wins: the higher score; if exactly equal, fewer rounds; if equal too, fewer actions.
    /// Two losses: fewer enemy hit points left; if equal, more rounds (survived longer).
    /// </summary>
    public static int Compare(in Outcome a, in Outcome b)
    {
        if (a.Won != b.Won) return a.Won ? 1 : -1;
        if (a.Won)
        {
            if (a.Score != b.Score) return a.Score > b.Score ? 1 : -1;
            if (a.Round != b.Round) return a.Round < b.Round ? 1 : -1;
            return b.Actions.CompareTo(a.Actions);
        }
        if (a.EnemyHp != b.EnemyHp) return a.EnemyHp < b.EnemyHp ? 1 : -1;
        return a.Round.CompareTo(b.Round);
    }
}

/// <summary>
/// The scoring module: says how good the end of a fight is. The tree only ever sees its numbers.
/// The unit is the hit point. Score = hit points left + a value per potion still held + values for permanent gains
/// made during the fight (maximum hit points, gold, extra rewards, deck cards that grew). All values come from the
/// table in the resource pack (data/values.json). Counters on relics are not looked at.
/// For the search and for training, an outcome is also written as one number between -1 and 1 (Value):
///   win   WinFloor..1    WinFloor + (1 - WinFloor) * score / best possible score
///   loss  -1..-WinFloor  -(WinFloor + (1 - WinFloor) * enemy hit points left / enemy hit points in total)
/// so every win is above every loss, with a gap in between.
/// </summary>
public static class Scoring
{
    private const string TablePath = "res://DeepSpire/data/values.json";
    public const float WinFloor = 0.2f;

    // ---- the value table ----
    private static double _maxHp = 0.5, _gold = 0.02, _rewardDefault = 0.5;
    private static readonly Dictionary<string, double> RewardValues = new();          // reward class name -> value
    private static readonly Dictionary<string, double> PotionByRarity = new();        // rarity name -> value
    private static readonly Dictionary<string, (double Hp, double MaxHpShare)> PotionById = new();   // potion id -> fixed value, plus a share of its holder's maximum hit points
    private static readonly Dictionary<string, (PropertyInfo? Property, string Name, double Value)[]> DeckGrowth = new();   // card id -> grown properties
    private static readonly Dictionary<PotionModel, (double Hp, double MaxHpShare)> PotionCache = new(ReferenceEqualityComparer.Instance);   // canonical potion -> value

    // ---- the fight being scored ----
    private static Facts _start;
    private static double _best = 1;       // the best score thought possible: full health with every potion kept
    private static int _enemyTotal = 1;

    public static bool Loaded { get; private set; }

    /// <summary>Reads the value table. Without a readable table the built-in defaults above are used (and an error is logged).</summary>
    public static void Load()
    {
        try
        {
            using Godot.FileAccess? file = Godot.FileAccess.Open(TablePath, Godot.FileAccess.ModeFlags.Read);
            if (file == null) { Log.Error($"DeepSpire: cannot open {TablePath}; using built-in values"); return; }
            using JsonDocument doc = JsonDocument.Parse(file.GetAsText());
            JsonElement root = doc.RootElement;
            _maxHp = root.GetProperty("max_hp").GetDouble();
            _gold = root.GetProperty("gold").GetDouble();
            foreach (JsonProperty p in root.GetProperty("extra_reward").EnumerateObject())
            {
                if (p.Name.StartsWith('_')) continue;   // a note for the reader of the file
                if (p.Name == "default") _rewardDefault = p.Value.GetDouble();
                else RewardValues[p.Name] = p.Value.GetDouble();
            }
            foreach (JsonProperty p in root.GetProperty("deck_card_growth").EnumerateObject())
            {
                if (p.Name.StartsWith('_')) continue;
                // "CARD_ID.Property": value per point
                int dot = p.Name.IndexOf('.');
                if (dot <= 0) { Log.Error($"DeepSpire: values.json: deck_card_growth key '{p.Name}' is not CARD_ID.Property"); continue; }
                string card = p.Name[..dot];
                var entry = ((PropertyInfo?)null, p.Name[(dot + 1)..], p.Value.GetDouble());
                DeckGrowth[card] = DeckGrowth.TryGetValue(card, out var have) ? Append(have, entry) : new[] { entry };
            }
            foreach (JsonProperty p in root.GetProperty("potion_by_rarity").EnumerateObject())
                if (!p.Name.StartsWith('_')) PotionByRarity[p.Name] = p.Value.GetDouble();
            foreach (JsonProperty p in root.GetProperty("potions").EnumerateObject())
            {
                if (p.Name.StartsWith('_')) continue;
                // a number, or { "hp": number, "max_hp_share": number } for a potion worth more to a bigger character
                if (p.Value.ValueKind == JsonValueKind.Number) { PotionById[p.Name] = (p.Value.GetDouble(), 0); continue; }
                double hp = p.Value.TryGetProperty("hp", out JsonElement h) ? h.GetDouble() : 0;
                double share = p.Value.TryGetProperty("max_hp_share", out JsonElement m) ? m.GetDouble() : 0;
                PotionById[p.Name] = (hp, share);
            }
            Loaded = true;
            Check();
            Log.Info($"DeepSpire: value table read: {PotionById.Count} potions listed, {DeckGrowth.Count} growing cards, {RewardValues.Count} reward kinds");
        }
        catch (Exception e)
        {
            Log.Error($"DeepSpire: reading {TablePath} failed; using built-in values: {e}");
        }
    }

    private static T[] Append<T>(T[] list, T item)
    {
        T[] longer = new T[list.Length + 1];
        list.CopyTo(longer, 0);
        longer[^1] = item;
        return longer;
    }

    /// <summary>Says in the log which table keys name nothing in this version of the game (a typo, or the game renamed something).</summary>
    private static void Check()
    {
        HashSet<string> potions = new();
        foreach (PotionModel p in ModelDb.AllPotions) potions.Add(p.Id.Entry);
        foreach (string id in PotionById.Keys)
            if (!potions.Contains(id)) Log.Error($"DeepSpire: values.json: no potion with id '{id}' in this game version");
        HashSet<string> cards = new();
        foreach (CardModel c in ModelDb.AllCards) cards.Add(c.Id.Entry);
        foreach (string id in DeckGrowth.Keys)
            if (!cards.Contains(id)) Log.Error($"DeepSpire: values.json: no card with id '{id}' in this game version");
    }

    /// <summary>The table value of one potion held by a character with this many maximum hit points: its own entry,
    /// else the entry of its rarity.</summary>
    public static double PotionValue(PotionModel potion, int maxHp)
    {
        PotionModel key = potion.CanonicalInstance ?? potion;
        if (!PotionCache.TryGetValue(key, out (double Hp, double MaxHpShare) value))
        {
            if (!PotionById.TryGetValue(potion.Id.Entry, out value))
                value = (PotionByRarity.TryGetValue(potion.Rarity.ToString(), out double byRarity) ? byRarity : 3, 0);
            PotionCache[key] = value;
        }
        return value.Hp + value.MaxHpShare * maxHp;
    }

    // ---- reading the position ----

    /// <summary>Reads the facts of the position the game stands at.</summary>
    public static Facts Capture()
    {
        Facts f = default;
        RunState run = RunManager.Instance.DebugOnlyGetState()!;
        CombatState? combat = Board.State;
        CombatRoom? room = run.CurrentRoom as CombatRoom;
        foreach (Player player in run.Players)
        {
            f.Hp += Math.Max(0, player.Creature.CurrentHp);
            f.MaxHp += player.Creature.MaxHp;
            f.Gold += player.Gold;
            foreach (PotionModel? potion in player.PotionSlots)
                if (potion != null) f.PotionValue += PotionValue(potion, player.Creature.MaxHp);
            if (room != null && room.ExtraRewards.TryGetValue(player, out List<Reward>? rewards))
                foreach (Reward reward in rewards) f.RewardValue += RewardValue(reward);
            if (DeckGrowth.Count > 0)
                foreach (CardModel card in player.Deck.Cards)
                    if (DeckGrowth.TryGetValue(card.Id.Entry, out var grown)) f.DeckValue += Grown(card, grown);
        }
        if (combat != null)
        {
            f.Round = combat.RoundNumber;
            foreach (Creature enemy in combat.Enemies)
            {
                f.EnemyMaxHp += enemy.MaxHp;
                if (enemy.IsAlive) f.EnemyHp += enemy.CurrentHp;
            }
        }
        return f;
    }

    private static double RewardValue(Reward reward)
    {
        if (reward is GoldReward gold) return gold.Amount > 0 ? gold.Amount * _gold : 0;
        return RewardValues.TryGetValue(reward.GetType().Name, out double value) ? value : _rewardDefault;
    }

    private static double Grown(CardModel card, (PropertyInfo? Property, string Name, double Value)[] grown)
    {
        double sum = 0;
        for (int i = 0; i < grown.Length; i++)
        {
            if (grown[i].Property == null)
            {
                PropertyInfo? found = card.GetType().GetProperty(grown[i].Name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (found == null || found.PropertyType != typeof(int))
                {
                    Log.Error($"DeepSpire: values.json: card {card.Id.Entry} has no whole-number property '{grown[i].Name}'");
                    grown[i].Value = 0;
                    found = typeof(CardModel).GetProperty(nameof(CardModel.CurrentUpgradeLevel))!;   // any int property: the value is 0 now
                }
                grown[i].Property = found;
            }
            if (grown[i].Value != 0) sum += (int)grown[i].Property!.GetValue(card)! * grown[i].Value;
        }
        return sum;
    }

    // ---- the fight ----

    /// <summary>Call when a fight has just been loaded, before any input: remembers what the fight started with.</summary>
    public static void FightStarted()
    {
        _start = Capture();
        _best = Math.Max(1, _start.MaxHp + _start.PotionValue);
        _enemyTotal = Math.Max(1, _start.EnemyMaxHp);
        Log.Info(FormattableString.Invariant(
            $"DeepSpire: fight starts with hp {_start.Hp}/{_start.MaxHp}, potions worth {_start.PotionValue:F1}, gold {_start.Gold}, enemy hp {_start.EnemyMaxHp}"));
    }

    /// <summary>The score, in hit points, the fight would have if it ended as a win with these facts.</summary>
    public static double Score(in Facts now) =>
        now.Hp + now.PotionValue
        + (now.MaxHp - _start.MaxHp) * _maxHp
        + (now.Gold - _start.Gold) * _gold
        + (now.RewardValue - _start.RewardValue)
        + (now.DeckValue - _start.DeckValue);

    public static Outcome Win(in Facts end, int actions) => new(true, Score(end), end.Hp, 0, end.Round, actions);

    public static Outcome Loss(in Facts end, int actions) => new(false, Score(end), end.Hp, end.EnemyHp, end.Round, actions);

    /// <summary>The value a win with this score has, on the -1..1 scale.</summary>
    public static float WinValue(double score) => WinFloor + (1 - WinFloor) * (float)Math.Clamp(score / _best, 0, 1);

    /// <summary>The value a loss with this many enemy hit points left has, on the -1..1 scale.</summary>
    public static float LossValue(int enemyHp, int enemyMaxHpNow)
    {
        int total = Math.Max(_enemyTotal, enemyMaxHpNow);
        return -(WinFloor + (1 - WinFloor) * (float)Math.Clamp((double)enemyHp / total, 0, 1));
    }

    public static float Value(in Outcome o) => o.Won ? WinValue(o.Score) : LossValue(o.EnemyHp, 0);

    /// <summary>The share of the enemies' hit points that is gone, 0..1.</summary>
    public static float Progress(in Facts now)
    {
        int total = Math.Max(_enemyTotal, now.EnemyMaxHp);
        return 1 - (float)Math.Clamp((double)now.EnemyHp / total, 0, 1);
    }

    /// <summary>A value on the -1..1 scale back in hit points, or null for a value in the loss range.</summary>
    public static double? ScoreOfValue(float value) => value < WinFloor ? null : (value - WinFloor) / (1 - WinFloor) * _best;
}
