// The place where the input modules join it.
#nullable disable
namespace SpireNet.Brain;

/// <summary>
/// What the input modules add to the main path of the network. A module reads the rows of the question (q) and knows something about the game: which relic is one
/// step before it goes off, how much an orb will do, which way on the map has how many rest sites. All arrays hold one row after the other, d numbers each, and are
/// changed in place; they may be longer than their rows. The calls come in this order, once per question.
/// </summary>
internal interface IExtra
{
    /// <param name="x">all rows: tokens, children, card numbers, options</param>
    /// <param name="before">one row, all 0: is added to GLOBAL before the first layer</param>
    /// <param name="after">one row, all 0: is added to GLOBAL after the last layer</param>
    void Rows(RowEncoder q, float[] x, float[] before, float[] after);

    /// <param name="own">tokens, behind them the children, with links and card numbers already in them and before the children go into their tokens</param>
    void Owners(RowEncoder q, float[] own);

    /// <param name="vars">the rows of the card numbers as they are after Rows; only to read</param>
    /// <param name="tokens">the tokens with everything that belongs to them, before the condition and the layers</param>
    /// <param name="after">per token, all 0: is added after the last layer</param>
    void Tokens(RowEncoder q, float[] vars, float[] tokens, float[] after);
}
