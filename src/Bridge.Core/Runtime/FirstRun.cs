namespace Bridge.Core.Runtime;

/// <summary>
/// Whether this install has never been used, which is the only state a first-run card belongs in.
///
/// The signal is the journal: the bridge records every tool call it runs, so a bridge with no rows has not done
/// anything yet. That is a fact about the install rather than about the last minute - a restart is not a fresh
/// install, and a window that shows the first-run card to somebody who has been using the product for a week is
/// a window that looks like it forgot him.
/// </summary>
public static class FirstRun
{
    /// <summary>True when nothing has ever been recorded: no tool call, no refused call, no answer.</summary>
    public static bool IsFresh(bool hasAnyJournalRow) => !hasAnyJournalRow;
}
