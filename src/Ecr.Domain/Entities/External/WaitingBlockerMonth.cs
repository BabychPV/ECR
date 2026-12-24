// src/Ecr.Domain/Entities/External/WaitingBlockerMonth.cs
namespace Ecr.Domain.Entities.External;

/// <summary>
/// One month that a set of blockers names (<see cref="WaitingCellValue.BlockersJson"/>), so that the list of documents reads no text. A set is
/// known by the hash of its text: another text is another set, a line here never changes. Whether a month still holds a value back is
/// not here, that is the state of the sheet.
/// </summary>
public sealed class WaitingBlockerMonth
{
    private WaitingBlockerMonth()
    {
    }

    /// <summary>SHA-256 of the text of the set.</summary>
    public byte[] BlockersHash { get; private set; } = [];

    /// <summary>Sheet.</summary>
    public int SheetDefId { get; private set; }

    /// <summary>Copy of the sheet; <c>0</c> — the original.</summary>
    public long CopyKey { get; private set; }

    /// <summary>Month.</summary>
    public int PeriodKey { get; private set; }
}
