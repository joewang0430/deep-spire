using System;
using System.Collections.Generic;
using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using DeepSpire.Core;
using DeepSpire.Solver;

namespace DeepSpire.Search;

public enum NodeKind : byte
{
    Ready,    // the player is to act
    Choice,   // the game waits for a card choice
    Won,      // the fight is over, won
    Lost,     // the fight is over, lost (or the round limit was reached)
    Dead,     // the game could not go on from here in the search (counted, never recommended)
}

/// <summary>One position in the tree.</summary>
public sealed class Node
{
    public Node? Parent;
    public int Index = -1;           // which move of the parent leads here
    public NodeKind Kind;
    public bool Exhausted;           // nothing left to search below: every line from here was followed to its end
    public bool HasBest;             // a line from here to the end of the fight is known
    public int BestChild = -1;       // the move that starts the best such line
    public Outcome Best;             // how that line ends
    public int N;                    // how many times the search came through here
    public int Round;                // the game's round number at this position
    public int Actions;              // cards, potions and end-turns played from the first position of the tree to here
    public float V;                  // the evaluator's value of this position (for a finished fight: its real value)
    public float Q;                  // the best value found at or below this position
    public float[]? P;               // the evaluator's number per move
    public Node?[]? Children;        // one slot per move; an empty slot is a move not tried yet. Null when the fight is over here.
    public Snapshot.Snap? Snap;      // the stored position; null means "get here by replaying the move from the parent"
    public LineMove? Move;           // description of the move that leads here, filled in when first needed

    public bool IsLive => Kind is NodeKind.Ready or NodeKind.Choice;
}

/// <summary>
/// The search tree. One call of Simulate adds one position:
///   1. walk down from the first position, at every position taking the move with the highest Q + U
///      (Q: best value found below the move; U: Cpuct * P * sqrt(visits of the position) / (1 + visits of the move)),
///      until a move that was not tried yet;
///   2. go to that position in the game (restore a stored position), play the move with the game's own rules;
///   3. if the fight is over there, score it; otherwise ask the evaluator for P and V;
///   4. walk back up: count the visit, and make every Q on the way the best Q among the moves tried below it.
/// The tree must be used while the game is in blind mode (Board.EnterBlind).
/// </summary>
public sealed class Tree
{
    public Node Root { get; private set; }
    public readonly IEvaluator Evaluator;
    public readonly IMoveFilter Filter;

    public float Cpuct = 0.7f;
    /// <summary>
    /// true: every new position is stored at once. false: a position is stored only when the search first goes
    /// below it (most positions are never gone below; getting to such a one costs replaying one move from its
    /// parent). May be changed at any time.
    /// </summary>
    public bool StoreLeaves;
    public int RoundCap = 100;       // a line that reaches this round counts as lost: no fight goes on for ever

    // counters
    public long Nodes, Snapshots, SnapshotBytes;
    public long Simulations, Wins, Losses, Dead, Inconsistent, Replays;
    public long TicksRestore, TicksStep, TicksSave, TicksEvaluate;
    public readonly Dictionary<string, int> DeadWhy = new();

    /// <summary>Estimated memory held by the tree.</summary>
    public long Bytes => SnapshotBytes + Nodes * 200;

    private readonly List<Move> _moves = new();

    /// <summary>Starts a tree at the position the game stands at; snap is that position, stored.</summary>
    public Tree(Snapshot.Snap snap, IEvaluator evaluator, IMoveFilter filter)
    {
        Evaluator = evaluator;
        Filter = filter;
        Root = new Node { Kind = NodeKind.Ready, Round = Board.State!.RoundNumber, N = 1 };
        OpenUp(Root, Moves());
        Root.Snap = snap;
        Nodes = 1; Snapshots = 1; SnapshotBytes = snap.Footprint;
    }

    /// <summary>The moves of the position the game stands at, without those the filter takes out.</summary>
    private List<Move> Moves()
    {
        List<Move> all = Board.ListMoves();
        if (Filter is AllowAllMoves) return all;
        _moves.Clear();
        foreach (Move m in all) if (Filter.Allows(m)) _moves.Add(m);
        return _moves;
    }

    /// <summary>Gives a new live position its move slots, P and V. The game stands at it.</summary>
    private void OpenUp(Node node, List<Move> moves)
    {
        if (moves.Count == 0) { Kill(node, "no move available"); return; }
        long t = Stopwatch.GetTimestamp();
        node.P = new float[moves.Count];
        node.V = node.Q = Evaluator.Evaluate(moves, node.P);
        TicksEvaluate += Stopwatch.GetTimestamp() - t;
        node.Children = new Node?[moves.Count];
    }

    private void Kill(Node node, string why)
    {
        node.Kind = NodeKind.Dead;
        node.Exhausted = true;
        node.V = node.Q = -1;
        node.Children = null;
        node.P = null;
        Dead++;
        DeadWhy[why] = DeadWhy.GetValueOrDefault(why) + 1;
    }

    // ---------- one simulation ----------

    /// <summary>Adds one position to the tree. Returns false when there is nothing left to search.</summary>
    public bool Simulate()
    {
        Node node = Root;
        if (node.Exhausted) return false;
        Simulations++;
        while (true)
        {
            int i = Select(node);
            Node? child = node.Children![i];
            if (child == null) { Expand(node, i); return true; }
            node = child;
        }
    }

    /// <summary>The move to follow from this position: the highest Q + U among the moves that still have something to search.</summary>
    private int Select(Node node)
    {
        Node?[] children = node.Children!;
        float[] p = node.P!;
        float sqrtN = MathF.Sqrt(node.N);
        bool isRoot = ReferenceEquals(node, Root);
        float best = float.NegativeInfinity;
        int bestI = -1;
        for (int i = 0; i < children.Length; i++)
        {
            Node? c = children[i];
            float score;
            if (c == null)
            {
                if (isRoot) return i;                       // at the first position every move is tried once before anything else
                score = node.V + Cpuct * p[i] * sqrtN;      // a move not tried yet counts as "as good as the position itself"
            }
            else
            {
                if (c.Exhausted) continue;
                score = c.Q + Cpuct * p[i] * sqrtN / (1 + c.N);
            }
            if (score > best) { best = score; bestI = i; }
        }
        return bestI;
    }

    /// <summary>Makes the game stand at this position. Returns false if that did not work (the position is then dead).</summary>
    private bool StandAt(Node node)
    {
        long t = Stopwatch.GetTimestamp();
        if (node.Snap != null)
        {
            Snapshot.Restore(node.Snap);
            TicksRestore += Stopwatch.GetTimestamp() - t;
            return true;
        }
        // not stored: its parent is (a position is stored when its first move is tried), so replay the move from there
        Node parent = node.Parent!;
        Snapshot.Restore(parent.Snap!);
        TicksRestore += Stopwatch.GetTimestamp() - t;
        List<Move> moves = Moves();
        if (node.Index >= moves.Count) { Inconsistent++; return false; }
        t = Stopwatch.GetTimestamp();
        StepResult r = Board.Step(moves[node.Index]);
        TicksStep += Stopwatch.GetTimestamp() - t;
        Replays++;
        if (KindOf(r) != node.Kind) { Inconsistent++; CleanUpAfter(r); return false; }
        return true;
    }

    private static NodeKind KindOf(StepResult r) => r switch
    {
        StepResult.Ready => NodeKind.Ready,
        StepResult.Choice => NodeKind.Choice,
        StepResult.Won => NodeKind.Won,
        StepResult.Lost => NodeKind.Lost,
        _ => NodeKind.Dead,
    };

    private static void CleanUpAfter(StepResult r)
    {
        if (r == StepResult.Stuck && !Board.Drain(200000)) Board.DiscardPending();
    }

    private void Store(Node node)
    {
        long t = Stopwatch.GetTimestamp();
        node.Snap = Snapshot.Save();
        TicksSave += Stopwatch.GetTimestamp() - t;
        Snapshots++;
        SnapshotBytes += node.Snap.Footprint;
    }

    /// <summary>Tries move i of this position for the first time.</summary>
    private void Expand(Node parent, int i)
    {
        bool stored = parent.Snap != null;
        if (!StandAt(parent))
        {
            // Cannot get back to a position that was reached before (it has no move tried yet, or it would be
            // stored): nothing below it can be searched.
            Kill(parent, "position could not be reached again");
            BackUp(parent, visit: false);
            return;
        }
        if (!stored) Store(parent);

        Node child = new() { Parent = parent, Index = i, N = 0 };
        Nodes++;
        try
        {

            List<Move> moves = Moves();
            if (moves.Count != parent.Children!.Length)
            {
                Inconsistent++;
                Kill(child, "move list changed");
            }
            else
            {
                Move move = moves[i];
                child.Actions = parent.Actions + (move.IsAction ? 1 : 0);
                long t = Stopwatch.GetTimestamp();
                StepResult r = Board.Step(move);
                TicksStep += Stopwatch.GetTimestamp() - t;
                Arrive(child, r);
            }
        }
        catch (Exception e)
        {
            Board.NoteError("expand: " + e);
            if (!Board.Drain(200000)) Board.DiscardPending();
            Kill(child, "exception: " + e.GetType().Name);
        }
        parent.Children![i] = child;
        BackUp(child, visit: true);
    }

    /// <summary>The game has just arrived at a new position: fill in what kind it is and what it is worth.</summary>
    private void Arrive(Node node, StepResult r)
    {
        node.Kind = KindOf(r);
        CombatState? state = Board.State;
        node.Round = state?.RoundNumber ?? node.Parent!.Round;
        switch (r)
        {
            case StepResult.Won:
                Finish(node, Scoring.Win(Scoring.Capture(), node.Actions));
                Wins++;
                break;
            case StepResult.Lost:
                Finish(node, Scoring.Loss(Scoring.Capture(), node.Actions));
                Losses++;
                break;
            case StepResult.Stuck:
                string why = Board.S.Stuck ?? "?";
                CleanUpAfter(r);
                Kill(node, why);
                break;
            default:
                if (node.Round >= RoundCap)
                {
                    node.Kind = NodeKind.Lost;
                    Finish(node, Scoring.Loss(Scoring.Capture(), node.Actions));
                    Losses++;
                    break;
                }
                OpenUp(node, Moves());
                if (node.IsLive && StoreLeaves) Store(node);
                break;
        }
    }

    private static void Finish(Node node, Outcome outcome)
    {
        node.Exhausted = true;
        node.HasBest = true;
        node.Best = outcome;
        node.V = node.Q = Scoring.Value(outcome);
    }

    /// <summary>From a position that is new or has changed, up to the first position: visits, Q, best finished line, "nothing left".</summary>
    private static void BackUp(Node from, bool visit)
    {
        if (visit) for (Node? n = from; n != null; n = n.Parent) n.N++;
        for (Node? p = from.Parent; p != null; p = p.Parent)
        {
            Node?[] children = p.Children!;
            float q = float.NegativeInfinity;
            bool open = false;
            for (int i = 0; i < children.Length; i++)
            {
                Node? c = children[i];
                if (c == null) { open = true; continue; }
                if (c.Q > q) q = c.Q;
                if (!c.Exhausted) open = true;
                if (c.HasBest && (!p.HasBest || Outcome.Compare(c.Best, p.Best) > 0))
                {
                    p.HasBest = true;
                    p.Best = c.Best;
                    p.BestChild = i;
                }
            }
            p.Q = q;
            p.Exhausted = !open;
        }
    }

    // ---------- keeping a part of the tree for the next position ----------

    /// <summary>
    /// Looks in the tree for the position with this checksum: the position the real fight is in now, `actions`
    /// player actions (cards, potions, end-turns) after the first position of the tree. Only positions exactly that
    /// many actions down are compared, at most `budget` of them.
    /// </summary>
    public Node? Find(uint hash, int actions, int budget, out int looked)
    {
        looked = 0;
        if (actions < 1) actions = 1;
        Queue<(Node Node, int Actions)> queue = new();
        Enqueue(queue, Root, 0);
        while (queue.Count > 0 && looked < budget)
        {
            (Node n, int done) = queue.Dequeue();
            if (n.Kind == NodeKind.Choice) { Enqueue(queue, n, done); continue; }   // the player is never handed a half-made card choice
            if (n.Kind != NodeKind.Ready) continue;
            if (done < actions) { Enqueue(queue, n, done); continue; }
            if (!StandAt(n)) continue;
            looked++;
            if (Board.Hash() == hash) return n;
        }
        return null;
    }

    /// <summary>Puts the tried moves of a position in line; `actions` is how many player actions led to that position.</summary>
    private static void Enqueue(Queue<(Node, int)> queue, Node parent, int actions)
    {
        if (parent.Children == null) return;
        // a move out of a card choice is a step of the same action; any other move is a new action
        int after = parent.Kind == NodeKind.Choice ? actions : actions + 1;
        foreach (Node? c in parent.Children) if (c != null) queue.Enqueue((c, after));
    }

    /// <summary>True if every move of the first position has been tried.</summary>
    public bool AllRootMovesTried
    {
        get
        {
            if (Root.Children == null) return true;
            foreach (Node? c in Root.Children) if (c == null) return false;
            return true;
        }
    }

    /// <summary>
    /// Makes `node` the first position of the tree and drops everything that is not below it. The game stands at
    /// that position; snap is that position, stored. Returns false if what is known about the node does not fit
    /// the position (nothing is changed then).
    /// </summary>
    public bool Rebase(Node node, Snapshot.Snap snap)
    {
        if (node.Kind != NodeKind.Ready || node.Children == null || node.Children.Length != Moves().Count) return false;
        node.Parent = null;
        node.Index = -1;
        node.Move = null;
        node.Snap = snap;
        Root = node;

        Nodes = 0; Snapshots = 0; SnapshotBytes = 0;
        Stack<Node> stack = new();
        stack.Push(node);
        while (stack.Count > 0)
        {
            Node n = stack.Pop();
            Nodes++;
            if (n.Snap != null) { Snapshots++; SnapshotBytes += n.Snap.Footprint; }
            if (n.Children == null) continue;
            foreach (Node? c in n.Children) if (c != null) stack.Push(c);
        }
        return true;
    }

    // ---------- reading the result ----------

    /// <summary>
    /// The line to show.
    /// If a line that ends in a win is known: the best of them (Outcome.Compare).
    /// If everything was searched and there is no win: the best losing line.
    /// Otherwise: from the first position on, always the move that was visited most.
    /// </summary>
    public List<Node> Line(out LineEnd ends)
    {
        List<Node> line = new();
        Node n = Root;
        if (n.HasBest && (n.Best.Won || n.Exhausted))
        {
            while (n.BestChild >= 0)
            {
                n = n.Children![n.BestChild]!;
                line.Add(n);
            }
            ends = n.Kind == NodeKind.Won ? LineEnd.Win : LineEnd.Loss;
            return line;
        }
        while (n.Children != null)
        {
            Node? most = null;
            foreach (Node? c in n.Children)
                if (c != null && c.Kind != NodeKind.Dead && (most == null || c.N > most.N)) most = c;
            if (most == null) break;
            n = most;
            line.Add(n);
        }
        ends = n.Kind == NodeKind.Won ? LineEnd.Win : n.Kind == NodeKind.Lost ? LineEnd.Loss : LineEnd.Open;
        return line;
    }

    /// <summary>The description of the move that leads to this position (kept once made).</summary>
    public LineMove Describe(Node node)
    {
        if (node.Move != null) return node.Move;
        LineMove m = new() { Kind = "?" };
        Node? parent = node.Parent;
        if (parent != null && StandAt(parent))
        {
            List<Move> moves = Moves();
            if (node.Index < moves.Count) m = Describe(moves[node.Index]);
        }
        node.Move = m;
        return m;
    }

    private static LineMove Describe(in Move move)
    {
        switch (move.Kind)
        {
            case MoveKind.PlayCard:
            case MoveKind.Pick:
            {
                string name = move.Card!.TitleLocString.GetFormattedText(), title = move.Card.Title;
                return new LineMove
                {
                    Kind = move.Kind == MoveKind.Pick ? "pick" : "card",
                    Id = move.Card.Id.Entry,
                    Suffix = title.StartsWith(name, StringComparison.Ordinal) ? title[name.Length..] : "",
                    Name = name,
                    TargetId = move.Target?.CombatId,
                    TargetName = move.Target?.Name ?? "",
                };
            }
            case MoveKind.UsePotion:
            {
                // a target is only worth showing when it is an enemy
                bool atEnemy = move.Target != null && move.Target.Side != move.Potion!.Owner.Creature.Side;
                return new LineMove
                {
                    Kind = "potion",
                    Id = move.Potion!.Id.Entry,
                    Name = move.Potion.Title.GetFormattedText(),
                    TargetId = atEnemy ? move.Target!.CombatId : null,
                    TargetName = atEnemy ? move.Target!.Name : "",
                };
            }
            case MoveKind.EndTurn:
                return new LineMove { Kind = "end_turn" };
            default:
                return new LineMove { Kind = "confirm" };
        }
    }
}
