using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Logging;

namespace DeepSpire.Core;

/// <summary>How the line in a result ends.</summary>
public enum LineEnd
{
    Open,   // the line does not reach the end of the fight (no finished line is known yet, or none is good enough to show)
    Win,    // the game itself said "won" at the end of the line
    Loss,   // the game itself said "lost" at the end of the line
}

/// <summary>One move of a line, described so that the player's game can show it in its own language.</summary>
public sealed class LineMove
{
    public string Kind = "";        // card, potion, end_turn, pick, confirm
    public string Id = "";          // id of the card or potion
    public string Suffix = "";      // what the game puts behind an upgraded card's name ("+", "+2")
    public string Name = "";        // its name in the solver's language, without the suffix (used if the id is unknown here)
    public uint? TargetId;          // the target's number in the fight
    public string TargetName = "";  // the target's name in the solver's language
}

/// <summary>
/// What the solver has found for one position: the data the panel shows. It is made in the solver, travels over the
/// link as one line of text, and is read here in the player's game. How it is shown is the panel's business alone.
/// </summary>
public sealed class SearchResult
{
    public int Position;              // the number of the position this result belongs to
    public LineEnd Ends;              // flag 1: does the line end in a win or a loss (or not at all yet)
    public bool Exhausted;            // flag 2: every line from this position was followed to its end; nothing better exists
    public string Paused = "";        // "" = searching (or finished); "tree" = the tree is at its memory limit; "memory" = the computer is short of memory
    public long Nodes;                // positions in the tree
    public double NodesPerSecond;     // new positions per second of searching, for this position
    public long TreeBytes;            // memory held by the tree
    public int HpNow;                 // the player's hit points at this position
    public int? HpEnd;                // hit points at the end of the line, when it reaches the end of the fight
    public double? Score;             // the line's score in hit points: exact when it reaches the end of the fight, else predicted (null if a loss is predicted)
    public int? EndRound;             // the round the fight ends in, when the line reaches the end of the fight
    public int? EnemyHpEnd;           // enemy hit points left at the end of a lost line
    public List<LineMove> Line = new();
    public string Note = "";          // for the log: how the tree for this position came about

    // ---- the newest result, for the panel ----

    /// <summary>The newest result for the position the player is looking at; null when there is none.</summary>
    public static SearchResult? Current { get; private set; }

    public static event Action? Changed;

    public static void Set(SearchResult? result)
    {
        if (result == null && Current == null) return;
        Current = result;
        if (Changed == null) return;
        foreach (Delegate handler in Changed.GetInvocationList())
        {
            try { ((Action)handler)(); }
            catch (Exception e) { Log.Error($"DeepSpire: search result handler failed: {e}"); }
        }
    }

    // ---- over the link ----

    /// <summary>The result as one word without spaces.</summary>
    public string Encode()
    {
        JsonArray line = new();
        foreach (LineMove m in Line)
        {
            line.Add(new JsonObject
            {
                ["k"] = m.Kind, ["id"] = m.Id, ["up"] = m.Suffix, ["name"] = m.Name, ["t"] = m.TargetId, ["tname"] = m.TargetName,
            });
        }
        JsonObject o = new()
        {
            ["position"] = Position, ["ends"] = Ends.ToString(), ["exhausted"] = Exhausted, ["paused"] = Paused,
            ["nodes"] = Nodes, ["nps"] = Math.Round(NodesPerSecond, 1), ["tree_bytes"] = TreeBytes,
            ["hp_now"] = HpNow, ["hp_end"] = HpEnd, ["score"] = Score, ["end_round"] = EndRound, ["enemy_hp_end"] = EnemyHpEnd,
            ["line"] = line, ["note"] = Note,
        };
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(o.ToJsonString()));
    }

    public static SearchResult Decode(string word)
    {
        JsonObject o = (JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(word)))!;
        SearchResult r = new()
        {
            Position = (int)o["position"]!,
            Ends = Enum.Parse<LineEnd>((string)o["ends"]!),
            Exhausted = (bool)o["exhausted"]!,
            Paused = (string)o["paused"]!,
            Nodes = (long)o["nodes"]!,
            NodesPerSecond = (double)o["nps"]!,
            TreeBytes = (long)o["tree_bytes"]!,
            HpNow = (int)o["hp_now"]!,
            HpEnd = (int?)o["hp_end"],
            Score = (double?)o["score"],
            EndRound = (int?)o["end_round"],
            EnemyHpEnd = (int?)o["enemy_hp_end"],
            Note = (string)o["note"]!,
        };
        foreach (JsonNode? n in (JsonArray)o["line"]!)
        {
            JsonObject m = (JsonObject)n!;
            r.Line.Add(new LineMove
            {
                Kind = (string)m["k"]!, Id = (string)m["id"]!, Suffix = (string)m["up"]!, Name = (string)m["name"]!,
                TargetId = (uint?)m["t"], TargetName = (string)m["tname"]!,
            });
        }
        return r;
    }
}
