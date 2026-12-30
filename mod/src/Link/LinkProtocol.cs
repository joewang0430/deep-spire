namespace DeepSpire.Link;

/// <summary>
/// What the player's game and the solver (the second, windowless copy of the game) agree on.
/// The same mod runs in both; the command-line switch below tells a copy that it is the solver.
/// They talk over a named pipe (a private two-way channel between two programs on the same computer);
/// messages are lines of text: a word, then its arguments separated by single spaces.
/// </summary>
internal static class LinkProtocol
{
    // command-line switches given to the solver copy
    public const string SolverArg = "deepspire-solver";   // "you are the solver"
    public const string PipeArg = "deepspire-pipe";       // name of the pipe to connect to

    // Set for the solver process and inherited by anything it starts. A copy that sees it never starts a solver
    // of its own, whatever its command line says: a second guard against copies starting copies.
    public const string SolverEnv = "DEEPSPIRE_SOLVER";

    // messages, player's game -> solver
    public const string Position = "position";            // "position NUMBER RECORDING": stand at this position. RECORDING is the
                                                          // game's own recording of the fight so far, base64. NUMBER counts up.
    public const string FightOver = "fight_over";         // the fight is finished or was left: drop it

    // messages, solver -> player's game
    public const string Ready = "ready";                  // finished loading, at the main menu
    public const string Synced = "synced";                // "synced NUMBER INFO": standing at position NUMBER, verified. INFO is for the log.
    public const string SyncFailed = "sync_failed";       // "sync_failed NUMBER REASON": could not get to position NUMBER
    public const string Result = "result";                // "result NUMBER DATA": what the search has found for position NUMBER so far.
                                                          // DATA is a SearchResult (SearchResult.Encode). Sent again whenever it is newer.
}
