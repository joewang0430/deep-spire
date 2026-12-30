using System.Collections.Generic;
using DeepSpire.Solver;

namespace DeepSpire.Search;

/// <summary>
/// Where the tree gets P and V from. Anything that can produce the two fits here: the stand-in below, a trained
/// network, somebody else's model behind an adapter.
/// </summary>
public interface IEvaluator
{
    /// <summary>
    /// Called while the game stands at the position to evaluate; moves are the moves available there.
    /// Fills priors with one number per move (P: how promising the move looks; they must add up to 1) and returns
    /// V: the value expected for the fight from here, on the scale of Scoring.Value (-1..1).
    /// </summary>
    float Evaluate(IReadOnlyList<Move> moves, float[] priors);
}

/// <summary>
/// Stand-in for the network, so the search can run before a network exists.
/// P: every move the same.
/// V: read off the position. With none of the enemies' hit points gone it is the value of losing right here; with
/// all of them gone it is the value of winning with the hit points, potions and gains held right now; in between
/// it moves from the one to the other in proportion.
/// </summary>
public sealed class StandInEvaluator : IEvaluator
{
    public float Evaluate(IReadOnlyList<Move> moves, float[] priors)
    {
        float p = 1f / moves.Count;
        for (int i = 0; i < moves.Count; i++) priors[i] = p;

        Facts now = Scoring.Capture();
        float progress = Scoring.Progress(now);
        return progress * Scoring.WinValue(Scoring.Score(now)) + (1 - progress) * Scoring.LossValue(now.EnemyHp, now.EnemyMaxHp);
    }
}

/// <summary>
/// Which moves the search may use. A move that is filtered out does not exist for the tree.
/// (For later settings such as "never use this potion".)
/// </summary>
public interface IMoveFilter
{
    bool Allows(in Move move);
}

public sealed class AllowAllMoves : IMoveFilter
{
    public bool Allows(in Move move) => true;
}
