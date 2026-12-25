namespace Ecr.Application.Common;

/// <summary>
/// Says that a list in an answer is a part of what there is: how many are shown and how many there are. <c>null</c> in its
/// place - the list is whole. One shape for every list that has a limit.
/// </summary>
/// <param name="Shown">How many items the list has.</param>
/// <param name="Total">How many there are; <c>null</c> - more than shown, not counted.</param>
public sealed record ListPart(int Shown, int? Total)
{
    /// <summary>The part of a list whose length is known; <c>null</c> when everything is shown.</summary>
    /// <param name="shown">How many are shown.</param>
    /// <param name="total">How many there are.</param>
    public static ListPart? Of(int shown, int total) => total > shown ? new ListPart(shown, total) : null;

    /// <summary>The part of a list read with one item more than is shown; <c>null</c> when there was no such item.</summary>
    /// <param name="shown">How many are shown.</param>
    /// <param name="more">Whether there are others.</param>
    public static ListPart? Open(int shown, bool more) => more ? new ListPart(shown, null) : null;
}
