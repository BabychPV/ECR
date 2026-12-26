// src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.Sheets.cs
using Ecr.Application.Ports;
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
/// Only sheets that can read the source count: with a formula that reads it or with calculation results (which source a methodology takes
/// its numbers from, directly or through its inputs, is not asked: such a sheet counts for every source). A sheet that takes such a number
/// from another sheet of the document by a formula is not found this way. The state <c>ApprovedOnly</c> is still judged per month.
/// </remarks>
internal sealed partial class DocumentSourceIssues
{
    /// <summary>What tells which sheets of a consumer month read a source.</summary>
    private readonly Dictionary<(long DocumentId, int PeriodKey), SourceReaders> readers = [];

    private Dictionary<long, List<SheetApproval>>? preparedApprovals;
    private Dictionary<long, Dictionary<int, List<ConsumerBinding>>>? preparedBindings;

    /// <summary>With drafts of many documents: the months that have sheet copies, and the months whose sheets are read together.</summary>
    private HashSet<(long DocumentId, int PeriodKey)>? preparedCopies;
    private List<(long DocumentId, int PeriodKey)>? preparedDrafts;

    /// <summary>Approval state of the original of a sheet for a month.</summary>
    private sealed record SheetApproval(long Id, long DocumentId, int PeriodKey, int SheetDefId, DocumentStatus Status, DateTime? ApprovedAt)
    {
        /// <summary>Approved, whatever the other sheets of the month are.</summary>
        public bool Approved => Status == DocumentStatus.Approved;
    }

    /// <summary>
    /// Reads together what <see cref="ListAsync"/> needs for many documents: approvals, links, recorded states and the journal of the sources.
    /// A document of the list costs no command of its own; a source document does, once for all documents that read it.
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
                .. bindings.SelectMany(d => d.Value.Select(p => new JudgedMonth(
                    d.Key, p.Key, approvals[d.Key].FindAll(s => s.PeriodKey == p.Key), p.Value))),
            ],
            ct).ConfigureAwait(false);
        return documents;
    }

    /// <summary>
    /// <see cref="ListAsync"/> with <c>drafts</c> for many documents: what they need is read together, so a document costs no command of
    /// its own; a source document does, once for all documents that read it. One instance answers one such question.
    /// </summary>
    /// <param name="months">Document - its periods; the project has all of them.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Document - its months calculated from source data that has changed since.</returns>
    public async Task<Dictionary<long, List<SourceIssueRow>>> ListDraftsAsync(
        IReadOnlyDictionary<long, IReadOnlyList<int>> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(months);
        var result = new Dictionary<long, List<SourceIssueRow>>();
        if (months.Count == 0 || !(await BindingKindsAsync(ct).ConfigureAwait(false)).Any)
        {
            return result;
        }

        var asked = months.SelectMany(m => m.Value.Select(p => (m.Key, p))).ToHashSet();
        preparedApprovals = (await ReadApprovalsAsync([.. months.Keys], [.. asked.Select(a => a.p).Distinct()], ct).ConfigureAwait(false))
            .Where(s => asked.Contains((s.DocumentId, s.PeriodKey)))
            .GroupBy(s => s.DocumentId)
            .ToDictionary(g => g.Key, g => g.ToList());
        preparedBindings = await DocumentSourceMonthGate.ConsumerBindingsOfDocumentsAsync(db, graph, months, ct).ConfigureAwait(false);
        preparedCopies = await MonthsWithCopiesAsync(asked, ct).ConfigureAwait(false);
        await LoadRecordedAsync(asked, ct).ConfigureAwait(false);
        preparedDrafts = [.. asked.Where(m => seen[m].Known is not null)];

        foreach (var (documentId, periods) in months)
        {
            var rows = (await ListAsync(documentId, periods, ct, drafts: true).ConfigureAwait(false)).ConvertAll(f => f.Row);
            if (rows.Count > 0)
            {
                result[documentId] = rows;
            }
        }

        return result;
    }

    /// <summary>A document in a month.</summary>
    private sealed record DocumentMonth(long DocumentId, int PeriodKey);

    private async Task<HashSet<(long DocumentId, int PeriodKey)>> MonthsWithCopiesAsync(
        IReadOnlyCollection<(long DocumentId, int PeriodKey)> months, CancellationToken ct)
    {
        var asked = PeriodsByDocument(months);
        return (await db.Database.SqlQuery<DocumentMonth>($"""
                SELECT a.D AS DocumentId, i.PeriodKey
                  FROM OPENJSON({asked}) WITH (D bigint '$.d', Periods nvarchar(max) '$.p' AS JSON) AS a
                 CROSS APPLY OPENJSON(a.Periods) AS p
                 CROSS APPLY (SELECT TOP (1) x.PeriodKey
                                FROM doc.TableInstance AS x WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                               WHERE x.PeriodKey = CAST(p.[value] AS int) AND x.DocumentId = a.D AND x.SheetCopyId IS NOT NULL) AS i
                """)
            .ToListAsync(ct).ConfigureAwait(false))
            .Select(m => (m.DocumentId, m.PeriodKey))
            .ToHashSet();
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

    /// <summary>What tells which sheets of a month read a source.</summary>
    /// <param name="Sheets">Original sheets of the month; about another one nothing is known.</param>
    /// <param name="WithResults">Sheets with calculation results: they can hold numbers of any source.</param>
    /// <param name="Formulas">Sheet - the templates of the sources its formulas read.</param>
    private sealed record SourceReaders(IReadOnlySet<int> Sheets, IReadOnlySet<int> WithResults, ILookup<int, int> Formulas)
    {
        /// <summary>The sheets that do not read the source. When none is known to read it, only those that read another one.</summary>
        public HashSet<int> Without(int sourceTemplateId)
        {
            var reading = Sheets.Where(s => WithResults.Contains(s) || Formulas[s].Contains(sourceTemplateId)).ToHashSet();
            return Sheets.Where(s => reading.Count > 0 || WithResults.Count > 0 ? !reading.Contains(s) : Formulas.Contains(s)).ToHashSet();
        }
    }

    /// <summary>A month of a consumer with the approvals of its sheets and its links.</summary>
    private sealed record JudgedMonth(long DocumentId, int PeriodKey, List<SheetApproval> Sheets, List<ConsumerBinding> Bindings)
    {
        /// <summary>The earliest approval among the approved sheets.</summary>
        public DateTime? ApprovedAt { get; } = EarliestApproval(Sheets);
    }

    /// <summary>Recorded states, the journal of the sources and the sheets that read one, for all asked months: one command each.</summary>
    private async Task ReadTogetherAsync(IReadOnlyCollection<JudgedMonth> months, CancellationToken ct)
    {
        var judgedMonths = months
            .Where(m => m.ApprovedAt is not null && m.Bindings.Exists(b => b.State == DocumentSourceState.Any))
            .ToList();
        if (judgedMonths.Count == 0)
        {
            return;
        }

        await LoadRecordedAsync([.. judgedMonths.Select(m => (m.DocumentId, m.PeriodKey))], ct).ConfigureAwait(false);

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

        // Which sheets read a source matters only where they do not stand or fall together, and most months of a list do.
        var bySheet = new List<(long DocumentId, int PeriodKey)>();
        foreach (var m in judgedMonths)
        {
            if (await IsJudgedBySheetAsync(m, ct).ConfigureAwait(false))
            {
                bySheet.Add((m.DocumentId, m.PeriodKey));
            }
        }

        if (bySheet.Count > 0)
        {
            await LoadJudgedSheetsAsync(bySheet, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether <see cref="ListAsync"/> will ask which sheets of the month read a source; everything it needs is read already.</summary>
    private async Task<bool> IsJudgedBySheetAsync(JudgedMonth m, CancellationToken ct)
    {
        var year = m.PeriodKey / 100;
        foreach (var binding in m.Bindings.Where(b => b.State == DocumentSourceState.Any))
        {
            if (await SourceYearAsync(binding, year, ct).ConfigureAwait(false) is not { } source)
            {
                if (!m.Sheets.TrueForAll(s => s.Approved)
                    && await VanishedSourceAsync(binding.Link.StatePrefix, year, m.DocumentId, m.PeriodKey, ct).ConfigureAwait(false) is not null)
                {
                    return true;
                }

                continue;
            }

            foreach (var month in DocumentSourceGate.OwnedMonths(binding.PeriodKind, m.PeriodKey % 100))
            {
                var change = await ChangeSinceApprovalAsync(
                    binding, source, year, month, m.ApprovedAt!.Value, m.DocumentId, m.PeriodKey, ct).ConfigureAwait(false);
                if (change.Changed
                    && !await StandTogetherAsync(binding.Link.StatePrefix, source, year, month, m.DocumentId, m.PeriodKey, m.Sheets, ct).ConfigureAwait(false))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a month of the source is not what the month of the consumer was approved with, and when it changed (<c>null</c> - the
    /// journal does not tell). Where a record from before F231 has nothing for a quarter the journal alone decides: an approved quarter gets no
    /// mark only because its period had another number in the record.
    /// </summary>
    private async Task<(bool Changed, DateTime? At)> ChangeSinceApprovalAsync(
        ConsumerBinding binding, SourceYear source, int year, int month, DateTime approvedAt, long consumerId, int consumerPeriod,
        CancellationToken ct)
    {
        var at = await SourceChangedAtAsync(source, year, month, approvedAt, consumerId, consumerPeriod, ct).ConfigureAwait(false);
        if (at is not null)
        {
            return (true, at);
        }

        var recorded = await RecordedAsync(consumerId, consumerPeriod, ct).ConfigureAwait(false);
        return (!RecordedWithoutQuarter(recorded.Known, binding.Link.StatePrefix, source, year, month)
                && await SourceStateChangedAsync(binding.Link.StatePrefix, source, year, month, consumerId, consumerPeriod, ct).ConfigureAwait(false),
            null);
    }

    /// <summary>All sheets of the month are approved and were calculated together: what is true for the month is true for each of them.</summary>
    private async Task<bool> StandTogetherAsync(
        string sourceKey, SourceYear source, int year, int month, long consumerId, int consumerPeriod, List<SheetApproval> sheets,
        CancellationToken ct)
    {
        if (!sheets.TrueForAll(s => s.Approved))
        {
            return false;
        }

        var known = (await RecordedAsync(consumerId, consumerPeriod, ct).ConfigureAwait(false)).Known;
        var key = StateKey(sourceKey, source.DocumentId, OwnerPeriod(source.PeriodKind, year, month));
        return known is null || sheets.TrueForAll(s => !known.ContainsKey(OwnState(s) + key));
    }

    /// <summary>Prefix of the state a sheet recorded when it was calculated apart from the others.</summary>
    private static string OwnState(SheetApproval sheet) => SheetPrefix((sheet.SheetDefId, null));

    /// <summary>What <see cref="SourceChangedAtAsync"/> asks for one month, for many months and documents in one command.</summary>
    /// <remarks>
    /// The run of the consumer is named with its project: the index of the current runs begins with it, and without it the runs of all
    /// documents are walked. A run belongs to the project of its document (<see cref="LoadRecordedAsync"/> relies on the same).
    /// </remarks>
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

    /// <summary>The approval a changed source is newer than.</summary>
    /// <param name="ApprovedAt">The earliest one.</param>
    /// <param name="SheetDefIds">The approved sheets that hold the older numbers; <c>null</c> - the month as a whole.</param>
    private sealed record StaleApproval(DateTime ApprovedAt, IReadOnlyList<int>? SheetDefIds);

    /// <summary>The sheets several findings are about; <c>null</c> - one of them is about the month as a whole.</summary>
    internal static IReadOnlyList<int>? SheetsOf(IEnumerable<SourceIssueFinding> findings)
    {
        var sheets = new SortedSet<int>();
        foreach (var finding in findings)
        {
            if (finding.SheetDefIds is not { } own)
            {
                return null;
            }

            sheets.UnionWith(own);
        }

        return [.. sheets];
    }

    /// <summary>Findings of one kind about one month are one row of the panel (<see cref="SourceIssueRow.Join"/>).</summary>
    private static SourceIssueFinding OneRow(IEnumerable<SourceIssueFinding> findings)
    {
        var all = findings.ToList();
        return all.Count == 1
            ? all[0]
            : all[0] with { Row = SourceIssueRow.Join([.. all.Select(f => f.Row)]), SheetDefIds = SheetsOf(all), PerSource = all };
    }

    /// <summary>These sheets, or <c>null</c> when none of them has a moment of approval.</summary>
    private static StaleApproval? StaleOf(List<SheetApproval> sheets, bool wholeMonth)
        => EarliestApproval(sheets) is { } at
            ? new StaleApproval(at, wholeMonth ? null : [.. sheets.Select(s => s.SheetDefId).Distinct().Order()])
            : null;

    /// <summary>
    /// A month of the source is not what the month of the consumer was calculated from: the approved sheets that hold the older numbers;
    /// <c>null</c> - none does.
    /// </summary>
    /// <param name="link">The source.</param>
    /// <param name="source">Chosen source document.</param>
    /// <param name="year">Year.</param>
    /// <param name="month">Month of the source.</param>
    /// <param name="consumerId">Consumer document.</param>
    /// <param name="consumerPeriod">Period of the consumer.</param>
    /// <param name="sheets">Approvals of that period.</param>
    /// <param name="changedAt">The last change of the source after the earliest approval, if the journal has one.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<StaleApproval?> StaleApprovalAsync(
        SourceLink link, SourceYear source, int year, int month, long consumerId, int consumerPeriod, List<SheetApproval> sheets,
        DateTime? changedAt, CancellationToken ct)
    {
        var sourceKey = link.StatePrefix;
        if (await StandTogetherAsync(sourceKey, source, year, month, consumerId, consumerPeriod, sheets, ct).ConfigureAwait(false))
        {
            return StaleOf(sheets, wholeMonth: true);
        }

        var known = (await RecordedAsync(consumerId, consumerPeriod, ct).ConfigureAwait(false)).Known;
        var key = StateKey(sourceKey, source.DocumentId, OwnerPeriod(source.PeriodKind, year, month));
        var older = new List<SheetApproval>();
        foreach (var sheet in await ReadingSheetsAsync(link.SourceTemplateId, consumerId, consumerPeriod, sheets, ct).ConfigureAwait(false))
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
            else if (RecordedWithoutQuarter(known, sourceKey, source, year, month))
            {
                stale = changedAt > sheet.ApprovedAt - ApprovalRaceMargin;
            }
            else
            {
                // The journal is read already; the present state of the source is asked only where the journal does not decide.
                stale = !known.TryGetValue(key, out var was)
                        || changedAt > sheet.ApprovedAt - ApprovalRaceMargin
                        || await DiffersFromNowAsync(was, source, year, month, ct).ConfigureAwait(false);
            }

            if (stale)
            {
                older.Add(sheet);
            }
        }

        return StaleOf(older, wholeMonth: false);
    }

    /// <summary>The approved sheets of the month that can hold numbers of the source; a sheet about which nothing tells is among them.</summary>
    private async Task<List<SheetApproval>> ReadingSheetsAsync(
        int sourceTemplateId, long consumerId, int consumerPeriod, List<SheetApproval> sheets, CancellationToken ct)
    {
        if (!readers.ContainsKey((consumerId, consumerPeriod)))
        {
            await LoadJudgedSheetsAsync([(consumerId, consumerPeriod)], ct).ConfigureAwait(false);
        }

        var without = readers[(consumerId, consumerPeriod)].Without(sourceTemplateId);
        return [.. sheets.Where(s => s.Approved && s.ApprovedAt is not null && !without.Contains(s.SheetDefId))];
    }
}
