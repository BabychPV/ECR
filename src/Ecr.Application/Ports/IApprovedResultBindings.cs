// src/Ecr.Application/Ports/IApprovedResultBindings.cs
namespace Ecr.Application.Ports;

/// <summary>
/// R4: the result bindings of a document's months. A month whose sheet is approved keeps the bindings it was approved with; the
/// present ones apply everywhere else.
/// </summary>
/// <remarks>
/// Implemented by the store behind <see cref="IMethodologyStore"/>. Everybody who shows, exports or carries over a result reads
/// through <see cref="ResultBindings.ReadAsync"/>; <c>IMethodologyStore.GetColumnResultBindingsAsync</c> gives the present
/// bindings and is for work on a template or a methodology (<c>ApprovedBindingReadersGuardTests</c>).
/// </remarks>
public interface IApprovedResultBindings
{
    /// <summary>Bindings of the tables for the named months.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months; for a year table also those that own its month columns.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="present"><c>false</c> - only what the approvals hold (an archived month has its own copy of the rest).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ResultBindings> GetResultBindingsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds, bool present, CancellationToken ct);

    /// <summary>
    /// The same with the present bindings but without the versions of the methodologies (<see cref="ColumnResultBinding.VersionIds"/>
    /// is empty): for who only names the methodologies of a table. One command once the approved sets are in memory.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months; for a year table also those that own its month columns.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ResultBindings> GetResultBindingsWithoutVersionsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>Code and name of the methodology of each binding, in the order of column and methodology; one command.</summary>
    /// <param name="bindings">Present or approved bindings.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ColumnBindingInfo>> DescribeBindingsAsync(
        IReadOnlyCollection<ColumnResultBinding> bindings, CancellationToken ct);
}

/// <summary>The bindings an approval holds for one table; an empty list - the table had none.</summary>
/// <param name="PeriodKey">Approved month.</param>
/// <param name="SheetCopyId">Sheet copy; <c>null</c> - the original.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="Bindings">Bindings in the order of their id.</param>
public sealed record ApprovedTableBindings(
    int PeriodKey, long? SheetCopyId, int TableDefId, IReadOnlyList<ColumnResultBinding> Bindings);

/// <summary>
/// What the approved months of a year hold for the columns of the whole year of one table (<c>cfg.v_YearResultBinding</c>): the number
/// lives in the first month, so the approval of any month decides about it.
/// </summary>
/// <param name="Year">Year.</param>
/// <param name="TableDefId">Table of an original sheet.</param>
/// <param name="ColumnDefIds">The columns the approvals decide, also those they hold with nothing.</param>
/// <param name="Bindings">Held bindings.</param>
public sealed record YearTableBindings(
    int Year, int TableDefId, IReadOnlySet<int> ColumnDefIds, IReadOnlyList<ColumnResultBinding> Bindings);

/// <summary>Result bindings per month and table; what an approval holds wins over the present ones.</summary>
public sealed class ResultBindings
{
    private readonly IReadOnlyList<ApprovedTableBindings> _approved;
    private readonly ILookup<int, ColumnResultBinding> _present;
    private readonly Dictionary<(int Period, long Copy, int Table), IReadOnlyList<ColumnResultBinding>> _held;
    private readonly IReadOnlyList<YearTableBindings> _ofYear;
    private readonly Dictionary<(int Year, int Table), YearTableBindings> _heldOfYear;

    /// <param name="present">Present bindings, in the order of their id.</param>
    /// <param name="approved">What the approvals hold.</param>
    /// <param name="ofYear">What the approvals hold for the columns of the whole year.</param>
    public ResultBindings(
        IReadOnlyList<ColumnResultBinding> present, IReadOnlyList<ApprovedTableBindings> approved,
        IReadOnlyList<YearTableBindings>? ofYear = null)
    {
        ArgumentNullException.ThrowIfNull(present);
        ArgumentNullException.ThrowIfNull(approved);
        _approved = approved;
        _present = present.ToLookup(b => b.TableDefId);
        _held = approved.ToDictionary(a => (a.PeriodKey, a.SheetCopyId ?? 0, a.TableDefId), a => a.Bindings);
        _ofYear = ofYear ?? [];
        _heldOfYear = _ofYear.ToDictionary(y => (y.Year, y.TableDefId));
    }

    /// <summary>Reads the bindings; a store that knows no approvals (a test double) gives the present ones for every month.</summary>
    /// <param name="methodologies">Store of the methodologies.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<ResultBindings> ReadAsync(
        IMethodologyStore methodologies, long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologies);
        return methodologies is IApprovedResultBindings store
            ? await store.GetResultBindingsAsync(documentId, periodKeys, tableDefIds, present: true, ct).ConfigureAwait(false)
            : new ResultBindings(await methodologies.GetColumnResultBindingsAsync(tableDefIds, ct).ConfigureAwait(false), []);
    }

    /// <summary>
    /// The bindings without the versions, for who only asks which methodologies belong to a table; <c>null</c> - the store knows no
    /// approvals (a test double): the caller asks it for the present ones.
    /// </summary>
    /// <param name="methodologies">Store of the methodologies.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<ResultBindings?> ReadWithoutVersionsAsync(
        IMethodologyStore methodologies, long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds,
        CancellationToken ct)
        => methodologies is IApprovedResultBindings store
            ? await store.GetResultBindingsWithoutVersionsAsync(documentId, periodKeys, tableDefIds, ct).ConfigureAwait(false)
            : null;

    /// <summary>
    /// The same for an archived month: what the approval holds, otherwise the copy of the archive (which was taken from the bindings
    /// present on the day of the archiving).
    /// </summary>
    /// <param name="methodologies">Store of the methodologies.</param>
    /// <param name="archive">Archived results and bindings.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="archivedPeriodKey">Archived month: the copy of this month is taken.</param>
    /// <param name="periodKeys">Months whose approvals are read.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<ResultBindings> ReadArchivedAsync(
        IMethodologyStore methodologies, IArchivedCalculationSnapshot archive, long documentId, int archivedPeriodKey,
        IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(archive);
        var copy = await archive.GetColumnResultBindingsAsync(archivedPeriodKey, tableDefIds, ct).ConfigureAwait(false);
        return methodologies is IApprovedResultBindings store
            ? (await store.GetResultBindingsAsync(documentId, periodKeys, tableDefIds, present: false, ct).ConfigureAwait(false))
                .WithPresent(copy)
            : new ResultBindings(copy, []);
    }

    /// <summary>The same approvals over other bindings (an archived month of a year).</summary>
    /// <param name="present">Bindings where no approval holds its own.</param>
    public ResultBindings WithPresent(IReadOnlyList<ColumnResultBinding> present) => new(present, _approved, _ofYear);

    /// <summary>
    /// Bindings of one table in one month, in the order of their id: of several with a number in the same cell the last one gives it.
    /// A column of the whole year that an approved month holds goes by what is held alone, so an approved blank cell stays blank.
    /// </summary>
    /// <param name="periodKey">Month (for a month column - the month that owns it).</param>
    /// <param name="sheetCopyId">Sheet copy; <c>null</c> - the original.</param>
    /// <param name="tableDefId">Table.</param>
    public IReadOnlyList<ColumnResultBinding> Of(int periodKey, long? sheetCopyId, int tableDefId)
    {
        IReadOnlyList<ColumnResultBinding> own =
            _held.TryGetValue((periodKey, sheetCopyId ?? 0, tableDefId), out var held) ? held : [.. _present[tableDefId]];
        if (sheetCopyId is not null || !_heldOfYear.TryGetValue((periodKey / 100, tableDefId), out var ofYear))
        {
            return own;
        }

        return [.. own.Where(b => !ofYear.ColumnDefIds.Contains(b.ColumnDefId)), .. ofYear.Bindings];
    }

    /// <summary>Methodologies bound to one table in one month, in ascending order.</summary>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetCopyId">Sheet copy; <c>null</c> - the original.</param>
    /// <param name="tableDefId">Table.</param>
    public IReadOnlyList<int> MethodologiesOf(int periodKey, long? sheetCopyId, int tableDefId)
        => [.. Of(periodKey, sheetCopyId, tableDefId).Select(b => b.MethodologyId).Distinct().Order()];

    /// <summary>Bindings of all tables of the original sheets in one month.</summary>
    /// <param name="periodKey">Month.</param>
    public IReadOnlyList<ColumnResultBinding> OfMonth(int periodKey)
        => [.. Tables().SelectMany(t => Of(periodKey, null, t))];

    /// <summary>Every binding of the table that applies in any of the months read.</summary>
    /// <param name="tableDefId">Table.</param>
    public IReadOnlyList<ColumnResultBinding> OfAnyMonth(int tableDefId)
        => [.. _present[tableDefId].Concat(_approved.Where(a => a.TableDefId == tableDefId).SelectMany(a => a.Bindings))
            .Concat(_ofYear.Where(y => y.TableDefId == tableDefId).SelectMany(y => y.Bindings))];

    private IEnumerable<int> Tables()
        => _present.Select(g => g.Key).Concat(_approved.Select(a => a.TableDefId)).Concat(_ofYear.Select(y => y.TableDefId)).Distinct();
}
