// src/Ecr.Expressions/Evaluation/IRegistryReasons.cs
namespace Ecr.Expressions.Evaluation;

/// <summary>Why a value read from a source is not there. A closed list: <c>IfAbsent</c> decides by it, never by the text of an error.</summary>
public enum RegistryMissCause : byte
{
    /// <summary>Not known: such an error is never caught.</summary>
    Unknown = 0,

    /// <summary>The entry is a draft, or was switched off.</summary>
    Draft = 1,

    /// <summary>The entry ended before the date.</summary>
    Ended = 2,

    /// <summary>The entry is not in force yet.</summary>
    NotYet = 3,

    /// <summary>Nothing is chosen in the row.</summary>
    NotChosen = 4,

    /// <summary>The owner has no such table.</summary>
    NoTable = 5,

    /// <summary>There is no such document.</summary>
    NoDocument = 6,

    /// <summary>More than one document fits: not caught.</summary>
    TwoDocuments = 7,

    /// <summary>The source is not approved: not caught.</summary>
    NotApproved = 8,

    /// <summary>The list has no such name: most often a misprint, so not caught.</summary>
    NoName = 9,
}

/// <summary>What a calculation says about a number it gave all the same.</summary>
public enum RegistryNote : byte
{
    /// <summary>The owner is a draft, or was switched off.</summary>
    Draft = 1,

    /// <summary>The owner ended before the month.</summary>
    Ended = 2,

    /// <summary>The owner starts after the month.</summary>
    NotYet = 3,

    /// <summary>The owner was in force on some days of the month only, and its rows are not counted.</summary>
    PartOfMonth = 4,

    /// <summary>No owner is chosen in the row.</summary>
    NotChosen = 5,

    /// <summary>The owner is in force and has no such row (a component missing in a composition).</summary>
    NoRow = 6,

    /// <summary>Some rows are hidden, and the condition does not say whether they are the ones: it cannot be told apart.</summary>
    Unclear = 7,

    /// <summary>The permit changes inside the history of the table, and the calculation does not read the history.</summary>
    HistoryNotRead = 8,

    /// <summary>The owner is in force, and some of its rows are switched off: the number is without them.</summary>
    RowsOff = 9,

    /// <summary>The document has no such table in the month: told whether a sum was asked for or a count, the reason itself does not say it.</summary>
    NoTable = 10,
}

/// <summary>An entry that is in the registry, but not in the snapshot.</summary>
/// <param name="RegistryCode">Its registry.</param>
/// <param name="EntryCode">Its code.</param>
/// <param name="Cause">
/// <see cref="RegistryMissCause.Draft"/>, <see cref="RegistryMissCause.Ended"/> or <see cref="RegistryMissCause.NotYet"/>;
/// <see cref="RegistryMissCause.Unknown"/> - in force itself, an owner above it is hidden.
/// </param>
/// <param name="ValidFrom">First day in force; <c>null</c> - no lower bound.</param>
/// <param name="ValidTo">First day it is not in force any more; <c>null</c> - no upper bound.</param>
/// <param name="Above">The next hidden owner above it; <c>null</c> - there is none.</param>
public sealed record RegistryHidden(
    string RegistryCode, string EntryCode, RegistryMissCause Cause, DateOnly? ValidFrom, DateOnly? ValidTo, RegistryHidden? Above = null);

/// <summary>
/// Who listens to the reasons of one calculation. Only methodologies have a listener, and only while the switch is on: without one every function answers as it always did.
/// </summary>
public interface IRegistryReasons
{
    /// <summary>The owner of the rows is hidden.</summary>
    /// <param name="owner">The hidden owner, with those above it.</param>
    /// <param name="summed">The function is a sum and no row counted; everything else keeps its answer.</param>
    /// <param name="ofRow">The owner was read from the row that is calculated, not from anywhere else.</param>
    /// <returns>The owner whose reason stands in place of the number; <c>null</c> - the number stays.</returns>
    public RegistryHidden? OwnerHidden(RegistryHidden owner, bool summed, bool ofRow);

    /// <summary>The document does not have the table the function reads.</summary>
    /// <param name="summed">The function is a sum; every other one keeps its answer.</param>
    /// <param name="described">A step is described, not calculated: nothing is told.</param>
    /// <returns><c>true</c> - a reason stands in place of the number.</returns>
    public bool TableMissing(bool summed, bool described);

    /// <summary>The owner is in force and rows of it counted, but this part of it is hidden.</summary>
    /// <param name="part">The hidden part.</param>
    public void PartHidden(RegistryHidden part);

    /// <summary>The number stays; it is told how it came about.</summary>
    /// <param name="note">What to tell.</param>
    public void Tell(RegistryNote note);
}
