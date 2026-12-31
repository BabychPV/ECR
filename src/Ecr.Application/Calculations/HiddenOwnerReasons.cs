// src/Ecr.Application/Calculations/HiddenOwnerReasons.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Calculations;

/// <summary>What a run knows about hidden owners before it calculates; read with the switches of the methodologies, in the same command.</summary>
/// <param name="GivesReason">
/// The switch <see cref="SettingKey"/>: a sum over the rows of a hidden owner gives a reason. Off - it gives 0, as before the switch.
/// </param>
/// <param name="WithHistory">Tables (<c>null</c> - the header) of documents that have a permit with a history.</param>
public sealed record HiddenOwnerRules(bool GivesReason, IReadOnlySet<(long DocumentId, int? TableDefId)> WithHistory)
{
    /// <summary>Row of <c>sys_ecr.SystemSetting</c>; no row - off. Other portions of F400 have switches of their own.</summary>
    public const string SettingKey = "Calculation:HiddenGivesReason";

    /// <summary>The switch is off and nothing is known.</summary>
    public static HiddenOwnerRules Off { get; } = new(false, new HashSet<(long, int?)>());

    /// <summary>Whether the permit of a row of this table may change inside its history, which a calculation does not read.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefId">Table; <c>null</c> - not known.</param>
    public bool HasHistory(long documentId, int? tableDefId)
        => WithHistory.Contains((documentId, null)) || (tableDefId is not null && WithHistory.Contains((documentId, tableDefId)));
}

/// <summary>
/// The hidden owners one methodology meets in one table. Not for several threads: the rows of a table go one after another.
/// </summary>
/// <param name="givesReason">Position of the switch.</param>
/// <param name="historyNotRead">The permits of the table have a history: which of them counts is not known, so no reason is given.</param>
/// <param name="monthStart">First day of the month.</param>
public sealed class HiddenOwnerReasons(bool givesReason, bool historyNotRead, DateOnly monthStart)
{
    private readonly HashSet<RegistryNote> _ofRow = [];

    /// <summary>The registries of the month, with a listener.</summary>
    /// <param name="snapshot">Registries on the last day of the month.</param>
    public IRegistrySnapshot OfMonth(IRegistrySnapshot snapshot) => new Listened(snapshot, new Listener(this, monthStart));

    /// <summary>The registries of one day (<c>registry as of</c>), with a listener: an owner hidden on this day is hidden.</summary>
    /// <param name="snapshot">Registries on the day of the row.</param>
    public IRegistrySnapshot OfDay(IRegistrySnapshot snapshot) => new Listened(snapshot, new Listener(this, null));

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

    private sealed class Listener(HiddenOwnerReasons all, DateOnly? monthStart) : IRegistryReasons
    {
        public bool MayRead => all.GivesReason;

        public RegistryHidden? OwnerHidden(RegistryHidden owner, bool summed)
        {
            if (all.HistoryNotRead)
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

            if (summed && all.GivesReason)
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
                if (link.Cause != RegistryMissCause.Ended || monthStart is null || link.ValidTo <= monthStart || link.ValidFrom >= link.ValidTo)
                {
                    return link;
                }

                from = link.ValidFrom > from ? link.ValidFrom : from;
                endedFirst = endedFirst is null || link.ValidTo < endedFirst.ValidTo ? link : endedFirst;
            }

            return endedFirst?.ValidTo <= from ? endedFirst : null;
        }

        public void Tell(RegistryNote note) => all._ofRow.Add(note);
    }

    private bool GivesReason => givesReason;

    private bool HistoryNotRead => historyNotRead;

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

    /// <summary>The entry a run stores.</summary>
    public CalculationIssueInput ToStore()
        => new(
            Row.TableInstanceId, Row.RowNumber, Row.RowKey.Length == 0 ? CalculationIssue.OtherCompositions : Row.RowKey, Row.MethodologyId,
            ICalculationIssueStore.RegistryNote, Note.ToString(), AffectedCount: Count);
}
