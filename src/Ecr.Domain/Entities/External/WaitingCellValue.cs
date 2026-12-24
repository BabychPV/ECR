// src/Ecr.Domain/Entities/External/WaitingCellValue.cs
namespace Ecr.Domain.Entities.External;

/// <summary>What brings a value that waits (<see cref="WaitingCellValue"/>).</summary>
public enum WaitingValueOrigin : byte
{
    /// <summary>Collected points folded into the cell.</summary>
    Collection = 1,

    /// <summary>An event of the source.</summary>
    Event = 2,

    /// <summary>The window of a row.</summary>
    RowWindow = 3,

    /// <summary>A permit.</summary>
    Permit = 4,
}

/// <summary>Why the last run did not write a waiting value.</summary>
public enum WaitingValueReason : byte
{
    /// <summary>An approved month shows the cell.</summary>
    ApprovedMonth = 1,

    /// <summary>The row was changed at the same time, again and again.</summary>
    WriteConflict = 2,

    /// <summary>The month of the cell is closed.</summary>
    PeriodClosed = 3,

    /// <summary>A person has to confirm the change.</summary>
    NeedsConfirmation = 4,

    /// <summary>A rule of the cell refuses the value.</summary>
    Rejected = 5,
}

/// <summary>
/// The present state of one automatic value that is not written because an approved month shows the cell: which value, since when and
/// what it waits for. One per cell and origin; it goes when the value is written or no longer waits.
/// </summary>
/// <remarks>
/// Not the source of the value: after the month is returned the source writes it again, this only tells the person.
/// The instance belongs to one document, table and sheet copy; the document and the table are kept for reading by document.
/// </remarks>
public sealed class WaitingCellValue
{
    private WaitingCellValue()
    {
    }

    /// <summary>A value that has just begun to wait.</summary>
    /// <param name="periodKey">Period of the instance that owns the cell.</param>
    /// <param name="tableInstanceId">Instance that owns the cell.</param>
    /// <param name="rowKey">Row.</param>
    /// <param name="columnDefId">Column.</param>
    /// <param name="origin">What brings it.</param>
    /// <param name="documentId">Document of the instance.</param>
    /// <param name="tableDefId">Table of the instance.</param>
    /// <param name="sourceEntityId">Source; <c>null</c> — a permit.</param>
    /// <param name="mapId">Mapping of the source or binding of the permit.</param>
    public WaitingCellValue(
        int periodKey, long tableInstanceId, string rowKey, int columnDefId, WaitingValueOrigin origin, long documentId, int tableDefId,
        int? sourceEntityId, int? mapId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKey);
        PeriodKey = periodKey;
        TableInstanceId = tableInstanceId;
        RowKey = rowKey;
        ColumnDefId = columnDefId;
        Origin = origin;
        DocumentId = documentId;
        TableDefId = tableDefId;
        SourceEntityId = sourceEntityId;
        MapId = mapId;
    }

    /// <summary>Period of the instance that owns the cell.</summary>
    public int PeriodKey { get; private set; }

    /// <summary>Instance that owns the cell.</summary>
    public long TableInstanceId { get; private set; }

    /// <summary>Row.</summary>
    public string RowKey { get; private set; } = null!;

    /// <summary>Column.</summary>
    public int ColumnDefId { get; private set; }

    /// <summary>What brings the value.</summary>
    public WaitingValueOrigin Origin { get; private set; }

    /// <summary>Document of the instance.</summary>
    public long DocumentId { get; private set; }

    /// <summary>Table of the instance.</summary>
    public int TableDefId { get; private set; }

    /// <summary>The value as text for a person; <c>null</c> — the source clears the cell.</summary>
    public string? Value { get; private set; }

    /// <summary>Why the last run did not write it.</summary>
    public WaitingValueReason Reason { get; private set; }

    /// <summary>What it waits for, as JSON (<c>WaitingBlocker</c>).</summary>
    public string BlockersJson { get; private set; } = "[]";

    /// <summary>SHA-256 of <see cref="BlockersJson"/> as the database holds it: the months of the set are in <see cref="WaitingBlockerMonth"/>.</summary>
    public byte[] BlockersHash { get; private set; } = [];

    /// <summary>Source; <c>null</c> — a permit.</summary>
    public int? SourceEntityId { get; private set; }

    /// <summary>Mapping of the source or binding of the permit: gone with it.</summary>
    public int? MapId { get; private set; }

    /// <summary>Since when THIS value waits (UTC); a repeated run with the same value does not move it.</summary>
    public DateTime Since { get; private set; }

    /// <summary>When a run last found it waiting (UTC).</summary>
    public DateTime LastSeenAt { get; private set; }

    /// <summary>
    /// When a person decided to leave the approved value (UTC); <c>null</c> — nobody has. It is about <see cref="Value"/>, another value of
    /// the source clears it, and about <see cref="LeftApproved"/>: another approved value makes it void.
    /// </summary>
    public DateTime? LeftAt { get; private set; }

    /// <summary>Who decided.</summary>
    public int? LeftByUserId { get; private set; }

    /// <summary>What stood in the cell when it was decided, as stored text; <c>null</c> — the cell was empty.</summary>
    public string? LeftApproved { get; private set; }

    /// <summary>Grows whenever a run finds the value waiting, on the clock of the database: an older run cannot remove the line.</summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>How often <see cref="LastSeenAt"/> is written while nothing else changes.</summary>
    public static readonly TimeSpan SeenEvery = TimeSpan.FromDays(1);

    /// <summary>Records what a run found.</summary>
    /// <param name="value">Value.</param>
    /// <param name="reason">Why it was not written.</param>
    /// <param name="blockersJson">What it waits for; <c>null</c> — the run did not get as far as that: as before.</param>
    /// <param name="utcNow">Time of the run.</param>
    /// <returns>Whether the row has to be saved.</returns>
    public bool Observe(string? value, WaitingValueReason reason, string? blockersJson, DateTime utcNow)
    {
        var blockers = blockersJson ?? BlockersJson;
        var isNew = Since == default;
        var valueChanged = isNew || !string.Equals(Value, value, StringComparison.Ordinal);
        if (!valueChanged
            && Reason == reason
            && string.Equals(BlockersJson, blockers, StringComparison.Ordinal)
            && utcNow - LastSeenAt < SeenEvery)
        {
            return false;
        }

        if (valueChanged)
        {
            Since = utcNow;

            // The decision was about the other value.
            LeftAt = null;
            LeftByUserId = null;
            LeftApproved = null;
        }

        Value = value;
        Reason = reason;
        BlockersJson = blockers;
        LastSeenAt = utcNow;
        return true;
    }
}
