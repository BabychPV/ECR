// src/Ecr.Application/Calculations/HiddenOwnerReasons.cs
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Calculations;

/// <summary>What a run knows about hidden owners before it calculates; read with the switches of the methodologies, in the same command.</summary>
/// <param name="GivesReason">
/// The switch <see cref="SettingKey"/>: a sum over the rows of a hidden owner gives a reason. Off - it gives 0, as before the switch, and nothing is told.
/// </param>
/// <param name="Histories">The permits of the document that change: their first change.</param>
public sealed record HiddenOwnerRules(bool GivesReason, PermitHistoryStarts Histories)
{
    /// <summary>Row of <c>sys_ecr.SystemSetting</c>; no row - off. Other portions of F400 have switches of their own.</summary>
    public const string SettingKey = "Calculation:HiddenGivesReason";

    /// <summary>The switch is off and nothing is known.</summary>
    public static HiddenOwnerRules Off { get; } = new(false, PermitHistoryStarts.None);

    /// <summary>Whether a stored value of the switch turns it on.</summary>
    /// <param name="value">Value; <c>null</c> - no row.</param>
    public static bool IsOn(string? value) => string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The first day from which another permit than the one in the cell counts. A calculation reads the cell only, so from that month on what it
/// says about the permit may be wrong; before it the cell is right.
/// </summary>
/// <param name="Header">Of any permit in the header; <c>null</c> - none changes.</param>
/// <param name="Rows">Of the rows, by table and key; a sheet and its copies are not told apart.</param>
public sealed record PermitHistoryStarts(DateOnly? Header, IReadOnlyDictionary<(int TableDefId, string RowKey), DateOnly> Rows)
{
    /// <summary>No permit changes.</summary>
    public static PermitHistoryStarts None { get; } = new(null, new Dictionary<(int, string), DateOnly>());

    /// <summary>Whether a permit of the header has changed by a day.</summary>
    /// <param name="lastDay">Last day of the month.</param>
    public bool InHeader(DateOnly lastDay) => Header <= lastDay;

    /// <summary>Whether a permit of any row has changed by a day.</summary>
    /// <param name="lastDay">Last day of the month.</param>
    public bool InAnyRow(DateOnly lastDay) => Rows.Values.Any(from => from <= lastDay);

    /// <summary>Whether a permit of the row has changed by a day.</summary>
    /// <param name="tableDefId">Table.</param>
    /// <param name="rowKey">Key of the row.</param>
    /// <param name="lastDay">Last day of the month.</param>
    public bool InRow(int tableDefId, string rowKey, DateOnly lastDay) => Rows.TryGetValue((tableDefId, rowKey), out var from) && from <= lastDay;
}

/// <summary>
/// The hidden owners one methodology meets in one table. Not for several threads: the rows of a table go one after another.
/// </summary>
/// <param name="rules">The switch, on, and the permits that change.</param>
/// <param name="monthStart">First day of the month.</param>
/// <param name="monthEnd">Last day of the month.</param>
public sealed class HiddenOwnerReasons(HiddenOwnerRules rules, DateOnly monthStart, DateOnly monthEnd)
{
    private readonly bool _headerChanges = rules.Histories.InHeader(monthEnd);
    private readonly bool _anyRowChanges = rules.Histories.InAnyRow(monthEnd);
    private bool _rowChanges = rules.Histories.InAnyRow(monthEnd);

    private readonly HashSet<RegistryNote> _ofRow = [];

    /// <summary>
    /// Everything a prepared methodology reads from registries and tables, with a listener: a run, a preview and a comparison give the same.
    /// </summary>
    /// <param name="prepared">Prepared methodology. Outermost: what is known about a snapshot is kept by the snapshot itself, which all share.</param>
    /// <param name="rules">The switch and the permits that change.</param>
    /// <returns>
    /// The same without a listener when the switch is off, or the methodology reads neither registries nor tables: nobody asks, nothing is told.
    /// </returns>
    public static (CalculationBindingContext Prepared, HiddenOwnerReasons? Reasons) Attach(CalculationBindingContext prepared, HiddenOwnerRules rules)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(rules);
        if (!rules.GivesReason || (prepared.Registries is null && prepared.Script is null))
        {
            return (prepared, null);
        }

        var reasons = new HiddenOwnerReasons(rules, prepared.Period.Start, prepared.Period.End);
        prepared = prepared with { TableReasons = new Listener(reasons, null) };
        if (prepared.Registries is not { } registries)
        {
            return (prepared, reasons);
        }

        var watched = prepared.WatchRegistries;
        return (prepared with
        {
            Registries = reasons.OfMonth(registries),
            WatchRegistries = ofDate => reasons.OfDay(watched?.Invoke(ofDate) ?? ofDate),
        }, reasons);
    }

    /// <summary>The registries of the month, with a listener.</summary>
    /// <param name="snapshot">Registries on the last day of the month.</param>
    public IRegistrySnapshot OfMonth(IRegistrySnapshot snapshot) => new Listened(snapshot, new Listener(this, monthStart));

    /// <summary>The registries of one day (<c>registry as of</c>), with a listener: an owner hidden on this day is hidden.</summary>
    /// <param name="snapshot">Registries on the day of the row.</param>
    public IRegistrySnapshot OfDay(IRegistrySnapshot snapshot) => new Listened(snapshot, new Listener(this, null));

    /// <summary>The row that is calculated next: only its own permits matter for what it reads from itself.</summary>
    /// <param name="tableDefId">Table; <c>null</c> - not known.</param>
    /// <param name="rowKey">Key; <c>null</c> - not a row.</param>
    public void Next(int? tableDefId, string? rowKey)
        => _rowChanges = _anyRowChanges && (tableDefId is not { } table || rowKey is null || rules.Histories.InRow(table, rowKey, monthEnd));

    /// <summary>What was told since the last call: of the row that has just been calculated.</summary>
    public IReadOnlyList<RegistryNote> TakeNew()
    {
        if (_ofRow.Count == 0)
        {
            return [];
        }

        RegistryNote[] taken = [.. _ofRow.Order()];
        _ofRow.Clear();
        return taken;
    }

    private DateOnly MonthStart => monthStart;

    private DateOnly MonthEnd => monthEnd;

    private sealed class Listener(HiddenOwnerReasons all, DateOnly? monthStart) : IRegistryReasons
    {
        public RegistryHidden? OwnerHidden(RegistryHidden owner, bool summed, bool ofRow)
        {
            if (all._headerChanges || (ofRow ? all._rowChanges : all._anyRowChanges))
            {
                Tell(RegistryNote.HistoryNotRead);
                return null;
            }

            // In force on some days of the month: they are not divided yet, so the number stays.
            if (HiddenAllMonth(owner) is not { } hidden)
            {
                Tell(RegistryNote.PartOfMonth);
                return null;
            }

            if (summed)
            {
                return hidden;
            }

            Tell(hidden.Cause switch
            {
                RegistryMissCause.Draft => RegistryNote.Draft,
                RegistryMissCause.NotYet => RegistryNote.NotYet,
                _ => RegistryNote.Ended,
            });
            return null;
        }

        /// <summary>
        /// The first owner of the chain that was not in force on any day of the month, or, when each of them was but never all together, the one
        /// that ended first; <c>null</c> - there were days on which all of them were in force.
        /// </summary>
        private RegistryHidden? HiddenAllMonth(RegistryHidden owner)
        {
            DateOnly? from = monthStart;
            RegistryHidden? endedFirst = null;
            for (var link = owner; link is not null; link = link.Above)
            {
                if (link.Cause == RegistryMissCause.Unknown)
                {
                    from = link.ValidFrom > from ? link.ValidFrom : from;
                    continue;
                }

                if (link.Cause != RegistryMissCause.Ended || monthStart is null || link.ValidTo <= monthStart || link.ValidFrom >= link.ValidTo)
                {
                    return link;
                }

                from = link.ValidFrom > from ? link.ValidFrom : from;
                endedFirst = endedFirst is null || link.ValidTo < endedFirst.ValidTo ? link : endedFirst;
            }

            return endedFirst?.ValidTo <= from ? endedFirst : null;
        }

        public bool TableMissing(bool summed, bool described)
        {
            if (!described)
            {
                Tell(RegistryNote.NoTable);
            }

            return summed;
        }

        /// <remarks>
        /// Only what somebody switched off: a row that ended, or starts later, was most often replaced by another one, and that is how it should be.
        /// </remarks>
        public void PartHidden(RegistryHidden part)
        {
            if (part.Cause == RegistryMissCause.Draft && !(part.ValidFrom > all.MonthEnd) && !(part.ValidTo <= (monthStart ?? all.MonthStart)))
            {
                Tell(RegistryNote.RowsOff);
            }
        }

        public void Tell(RegistryNote note) => all._ofRow.Add(note);
    }

    private sealed class Listened(IRegistrySnapshot inner, IRegistryReasons reasons) : IRegistrySnapshot
    {
        public IReadOnlyList<long>? GetEntries(string registryCode) => inner.GetEntries(registryCode);

        public IReadOnlyList<long>? FindByPrimaryKey(string registryCode, IReadOnlyList<ExpressionValue> keyParts)
            => inner.FindByPrimaryKey(registryCode, keyParts);

        public IReadOnlyList<long>? FindReferencing(string registryCode, string lookupFieldCode, long targetEntryId)
            => inner.FindReferencing(registryCode, lookupFieldCode, targetEntryId);

        public IReadOnlyList<long>? FindReferencingBoth(
            string registryCode, string firstLookupFieldCode, long firstTarget, string secondLookupFieldCode, long secondTarget)
            => inner.FindReferencingBoth(registryCode, firstLookupFieldCode, firstTarget, secondLookupFieldCode, secondTarget);

        public ExpressionValue GetField(long entryId, string fieldCode) => inner.GetField(entryId, fieldCode);

        public string? RegistryOf(long entryId) => inner.RegistryOf(entryId);

        public RegistryHidden? HiddenAs(long entryId) => inner.HiddenAs(entryId);

        public bool HasHidden(string registryCode) => inner.HasHidden(registryCode);

        public bool IsOwnerField(string registryCode, string fieldCode) => inner.IsOwnerField(registryCode, fieldCode);

        public string? TargetOf(string registryCode, string fieldCode) => inner.TargetOf(registryCode, fieldCode);

        public IReadOnlyList<RegistryHidden> HiddenPartsOf(long ownerId) => inner.HiddenPartsOf(ownerId);

        public IRegistryReasons? Reasons => reasons;
    }
}

/// <summary>What a table was told about its numbers.</summary>
/// <param name="Row">The first row it is about.</param>
/// <param name="Note">What was told.</param>
/// <param name="Count">How many rows it is about.</param>
public sealed record HiddenOwnerNote(RejectedRow Row, RegistryNote Note, int Count = 1)
{
    /// <summary>One entry for each table and note.</summary>
    /// <param name="notes">All notes of a run.</param>
    public static IEnumerable<HiddenOwnerNote> PerTable(IEnumerable<HiddenOwnerNote> notes)
    {
        ArgumentNullException.ThrowIfNull(notes);

        return notes
            .GroupBy(n => (n.Row.TableInstanceId, n.Note))
            .OrderBy(g => g.Key.TableInstanceId).ThenBy(g => g.Key.Note)
            .Select(g => new HiddenOwnerNote(
                g.OrderBy(n => n.Row.RowNumber).ThenBy(n => n.Row.MethodologyId).First().Row, g.Key.Note,
                g.DistinctBy(n => n.Row.RowKey).Count()));
    }

    /// <summary>The notes of a month as a document shows them.</summary>
    /// <param name="rows">Stored entries of the tables the reader sees.</param>
    /// <param name="periodKey">The month.</param>
    /// <returns><c>null</c> - none.</returns>
    public static IReadOnlyList<RegistryNoteDto>? OfMonth(IEnumerable<CalculationIssueRow> rows, int periodKey)
    {
        ArgumentNullException.ThrowIfNull(rows);

        RegistryNoteDto[] found =
        [
            .. rows.Where(r => r.StepCode is not null)
                .Select(r => new RegistryNoteDto(periodKey, r.StepCode!, r.TableCode, r.SheetCopyId, r.AffectedCount ?? 1))
                .OrderBy(n => n.TableCode, StringComparer.Ordinal).ThenBy(n => n.SheetCopyId).ThenBy(n => n.Note, StringComparer.Ordinal),
        ];
        return found.Length == 0 ? null : found;
    }

    /// <summary>The entry a run stores.</summary>
    public CalculationIssueInput ToStore()
        => new(
            Row.TableInstanceId, Row.RowNumber, Row.RowKey.Length == 0 ? CalculationIssue.OtherCompositions : Row.RowKey, Row.MethodologyId,
            ICalculationIssueStore.RegistryNote, Note.ToString(), AffectedCount: Count);
}
