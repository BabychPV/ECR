// src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.Sheets.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// A source in the state <c>Any</c> is judged per approved SHEET, not per month: an approved sheet keeps its numbers whatever the other
/// sheets of the month do, so a source that changed since is named as soon as one sheet is approved. The panel and the document list ask
/// the same code; the list reads what all its documents need together (<see cref="PrepareAsync"/>).
/// </summary>
/// <remarks>
/// Only sheets that can read a source count: with calculation results or with a formula that reads a source document. A sheet that takes
/// such a number from another sheet of the document is not found this way. The state <c>ApprovedOnly</c> is still judged per month.
/// </remarks>
internal sealed partial class DocumentSourceIssues
{
    /// <summary>Approved sheets of a consumer month that surely read no source.</summary>
    private readonly Dictionary<(long DocumentId, int PeriodKey), IReadOnlySet<int>> silent = [];

    private Dictionary<long, List<SheetApproval>>? preparedApprovals;
    private Dictionary<long, Dictionary<int, List<ConsumerBinding>>>? preparedBindings;
    private IReadOnlyCollection<(long DocumentId, int PeriodKey)> preparedMonths = [];

    /// <summary>Approval state of the original of a sheet for a month.</summary>
    private sealed record SheetApproval(long Id, long DocumentId, int PeriodKey, int SheetDefId, DocumentStatus Status, DateTime? ApprovedAt)
    {
        /// <summary>Approved, whatever the other sheets of the month are.</summary>
        public bool Approved => Status == DocumentStatus.Approved;
    }

    /// <summary>
    /// Reads together what <see cref="ListAsync"/> needs for many documents, so that a document of the list costs no command of its own:
    /// approvals, sources, recorded states and the journal of the sources.
    /// </summary>
    /// <param name="months">Document - its periods.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Documents that have something to judge.</returns>
    public async Task<IReadOnlyList<long>> PrepareAsync(IReadOnlyDictionary<long, IReadOnlyList<int>> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(months);
        var kinds = await BindingKindsAsync(ct).ConfigureAwait(false);
        if (!kinds.Any && !kinds.ApprovedOnly)
        {
            return [];
        }

        var asked = months.SelectMany(m => m.Value.Select(p => (m.Key, p))).ToHashSet();
        var approvals = (await ReadApprovalsAsync([.. months.Keys], [.. asked.Select(a => a.p).Distinct()], ct).ConfigureAwait(false))
            .Where(s => asked.Contains((s.DocumentId, s.PeriodKey)))
            .GroupBy(s => s.DocumentId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Without an approved sheet no source can have changed after an approval, in either state of a link.
        var documents = approvals.Where(d => d.Value.Exists(s => s.Approved)).Select(d => d.Key).Order().ToList();
        var bindings = await DocumentSourceMonthGate
            .ConsumerBindingsOfDocumentsAsync(db, graph, documents.ToDictionary(d => d, d => months[d]), ct).ConfigureAwait(false);
        (preparedApprovals, preparedBindings) = (approvals, bindings);
        await ReadTogetherAsync(
            [
                .. bindings.SelectMany(d => d.Value.Select(p => (
                    d.Key, p.Key, EarliestApproval(approvals[d.Key].Where(s => s.PeriodKey == p.Key)), p.Value))),
            ],
            ct).ConfigureAwait(false);
        return documents;
    }

    /// <summary>Approvals of the document for the periods: read before for all documents of the list, or now.</summary>
    private async Task<List<SheetApproval>> ApprovalsAsync(long documentId, List<int> periodKeys, CancellationToken ct)
        => preparedApprovals is null
            ? await ReadApprovalsAsync([documentId], periodKeys, ct).ConfigureAwait(false)
            : [.. (preparedApprovals.GetValueOrDefault(documentId) ?? []).Where(s => periodKeys.Contains(s.PeriodKey))];

    private Task<List<SheetApproval>> ReadApprovalsAsync(List<long> documentIds, List<int> periodKeys, CancellationToken ct)
        => db.ApprovalStates.AsNoTracking()
            .Where(s => documentIds.Contains(s.DocumentId) && s.SheetCopyId == null && periodKeys.Contains(s.PeriodKey))
            .Select(s => new SheetApproval(s.Id, s.DocumentId, s.PeriodKey, s.SheetDefId, s.Status, s.ApprovedAt))
            .ToListAsync(ct);

    /// <summary>The earliest approval among the approved sheets; <c>null</c> - none is approved.</summary>
    private static DateTime? EarliestApproval(IEnumerable<SheetApproval> sheets) => sheets.Where(s => s.Approved).Min(s => s.ApprovedAt);

    /// <summary>Recorded states and the journal of the sources for all asked months, one command each.</summary>
    private async Task ReadTogetherAsync(
        IReadOnlyCollection<(long DocumentId, int PeriodKey, DateTime? ApprovedAt, List<ConsumerBinding> Bindings)> months, CancellationToken ct)
    {
        var judgedMonths = months
            .Where(m => m.ApprovedAt is not null && m.Bindings.Exists(b => b.State == DocumentSourceState.Any))
            .ToList();
        if (judgedMonths.Count == 0)
        {
            return;
        }

        preparedMonths = [.. judgedMonths.Select(m => (m.DocumentId, m.PeriodKey))];
        await LoadRecordedAsync(preparedMonths, ct).ConfigureAwait(false);

        var wanted = new Dictionary<(long DocumentId, int PeriodKey, DateTime Since, long ConsumerId, int ConsumerPeriod), SourceYear>();
        foreach (var m in judgedMonths)
        {
            var year = m.PeriodKey / 100;
            foreach (var binding in m.Bindings.Where(b => b.State == DocumentSourceState.Any))
            {
                if (await SourceYearAsync(binding, year, ct).ConfigureAwait(false) is not { } source)
                {
                    continue;
                }

                foreach (var month in DocumentSourceGate.OwnedMonths(binding.PeriodKind, m.PeriodKey % 100))
                {
                    var key = (
                        source.DocumentId, OwnerPeriod(source.PeriodKind, year, month), m.ApprovedAt!.Value - ApprovalRaceMargin,
                        m.DocumentId, m.PeriodKey);
                    if (!changes.ContainsKey(key))
                    {
                        wanted[key] = source;
                    }
                }
            }
        }

        await LoadChangesAsync(wanted, ct).ConfigureAwait(false);
    }

    /// <summary>What <see cref="SourceChangedAtAsync"/> asks for one month, for many months and documents in one command.</summary>
    private async Task LoadChangesAsync(
        Dictionary<(long DocumentId, int PeriodKey, DateTime Since, long ConsumerId, int ConsumerPeriod), SourceYear> wanted, CancellationToken ct)
    {
        if (wanted.Count == 0)
        {
            return;
        }

        foreach (var source in wanted.Values.Distinct().Where(s => s.ColumnIds is null))
        {
            source.ColumnIds = await db.ColumnDefs.AsNoTracking()
                .Where(c => source.TableIds.Contains(c.TableDefId))
                .Select(c => c.Id)
                .ToListAsync(ct).ConfigureAwait(false);
        }

        var keys = wanted.Keys.ToList();
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var asked = System.Text.Json.JsonSerializer.Serialize(keys.Select((k, n) => new
        {
            n,
            d = k.DocumentId,
            p = k.PeriodKey,
            s = k.Since.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", culture),
            c = k.ConsumerId,
            m = k.ConsumerPeriod,
        }));
        var columns = System.Text.Json.JsonSerializer.Serialize(
            wanted.Select(w => (w.Key.DocumentId, w.Value.ColumnIds)).DistinctBy(w => w.DocumentId)
                .SelectMany(w => w.ColumnIds!.Select(c => new { d = w.DocumentId, c })));
        var found = await db.Database
            .SqlQueryRaw<ChangeRow>(
                """
                WITH w AS (SELECT j.N, j.D, j.P, j.Since, j.C, j.M
                             FROM OPENJSON(@asked) WITH (N int '$.n', D bigint '$.d', P int '$.p', Since datetime2(7) '$.s', C bigint '$.c', M int '$.m') AS j),
                     cols AS (SELECT j.D, j.C FROM OPENJSON(@columns) WITH (D bigint '$.d', C int '$.c') AS j)
                SELECT w.N AS Number, x.ChangedAt
                  FROM w
                 CROSS APPLY (SELECT MAX(g.LastAt) AS ChangedAt
                                FROM (SELECT c.ColumnDefId, MAX(c.ChangedAt) AS LastAt
                                        FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                                       WHERE c.DocumentId = w.D AND c.PeriodKey = w.P AND c.ChangedAt > w.Since
                                         AND c.Id > ISNULL((SELECT MAX(r.InputsCellChangeWatermark)
                                                              FROM doc.Document AS d
                                                              JOIN calc.CalculationRun AS r ON r.ProjectId = d.ProjectId AND r.DocumentId = d.Id
                                                             WHERE d.Id = w.C AND r.PeriodKey = w.M AND r.Status = N'Current'), 0)
                                         AND c.Origin NOT IN (N'CalcError', N'CalcErrorResolved')
                                       GROUP BY c.ColumnDefId) AS g
                               WHERE EXISTS (SELECT 1 FROM cols WHERE cols.D = w.D AND cols.C = g.ColumnDefId)) AS x
                """,
                new Microsoft.Data.SqlClient.SqlParameter("@asked", asked),
                new Microsoft.Data.SqlClient.SqlParameter("@columns", columns))
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var row in found)
        {
            changes[keys[row.Number]] = row.ChangedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
        }
    }

    /// <summary>One asked month of <see cref="LoadChangesAsync"/>.</summary>
    private sealed record ChangeRow(int Number, DateTime? ChangedAt);

    /// <summary>
    /// A month of the source is not what the month of the consumer was calculated from: the earliest approval among the approved sheets
    /// that hold the older numbers; <c>null</c> - none does.
    /// </summary>
    /// <param name="sourceKey">Prefix of the source.</param>
    /// <param name="source">Chosen source document.</param>
    /// <param name="year">Year.</param>
    /// <param name="month">Month of the source.</param>
    /// <param name="consumerId">Consumer document.</param>
    /// <param name="consumerPeriod">Period of the consumer.</param>
    /// <param name="sheets">Approvals of that period.</param>
    /// <param name="changedAt">The last change of the source after the earliest approval, if the journal has one.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<DateTime?> StaleSheetsApprovedAtAsync(
        string sourceKey, SourceYear source, int year, int month, long consumerId, int consumerPeriod, List<SheetApproval> sheets,
        DateTime? changedAt, CancellationToken ct)
    {
        var known = (await RecordedAsync(consumerId, consumerPeriod, ct).ConfigureAwait(false)).Known;
        var key = StateKey(sourceKey, source.DocumentId, OwnerPeriod(source.PeriodKind, year, month));

        // All sheets approved and calculated together: the month decides for all of them.
        if (sheets.TrueForAll(s => s.Approved && known?.ContainsKey(OwnState(s) + key) != true))
        {
            return EarliestApproval(sheets);
        }

        DateTime? earliest = null;
        foreach (var sheet in await ReadingSheetsAsync(consumerId, consumerPeriod, sheets, ct).ConfigureAwait(false))
        {
            bool stale;
            if (known is null)
            {
                stale = true; // what the numbers were calculated from is not known: named, as for a whole month
            }
            else if (known.TryGetValue(OwnState(sheet) + key, out var own))
            {
                // The sheet was calculated apart from the others: the journal is no witness, its boundary is that of the month.
                stale = await DiffersFromNowAsync(own, source, year, month, ct).ConfigureAwait(false);
            }
            else
            {
                stale = !known.TryGetValue(key, out var was)
                        || await DiffersFromNowAsync(was, source, year, month, ct).ConfigureAwait(false)
                        || changedAt > sheet.ApprovedAt - ApprovalRaceMargin;
            }

            if (stale && (earliest is null || sheet.ApprovedAt < earliest))
            {
                earliest = sheet.ApprovedAt;
            }
        }

        return earliest;

        static string OwnState(SheetApproval sheet) => SheetPrefix((sheet.SheetDefId, null));
    }

    /// <summary>The approved sheets of the month that can hold numbers of a source; a sheet about which nothing tells is among them.</summary>
    private async Task<List<SheetApproval>> ReadingSheetsAsync(
        long consumerId, int consumerPeriod, List<SheetApproval> sheets, CancellationToken ct)
    {
        if (!silent.ContainsKey((consumerId, consumerPeriod)))
        {
            // The other months of the same answer ask next: read for all of them.
            await LoadJudgedSheetsAsync([(consumerId, consumerPeriod), .. preparedMonths], ct).ConfigureAwait(false);
        }

        var without = silent[(consumerId, consumerPeriod)];
        return [.. sheets.Where(s => s.Approved && s.ApprovedAt is not null && !without.Contains(s.SheetDefId))];
    }
}
