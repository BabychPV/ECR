// src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Planned.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// F268: which approved months a move will mark, before it is made. ⛔ Who reads what and from which month is asked of the same rules as after the move
/// (<see cref="FormulasOfVersion"/>, <see cref="ReadsChangedAsync"/>, <see cref="LaterAsync"/>, <see cref="Published"/>); only "what was changed" comes from
/// the plan and not from the journal. Two kinds of marks: a value the sheet reads of another month or sheet, and its own number that would be another one
/// today (<c>ApprovedMonthMarks</c>).
/// </content>
/// <remarks>
/// A mark too many: a new number that turns out the same, an approved cell that holds no number, a copy of a sheet (its months count as those of the
/// original), a mark that is there already.
/// </remarks>
internal static partial class ApprovedReadsMark
{
    /// <summary>The number of a period is a bit; a project of more periods in a year has no formula that reads another one of them.</summary>
    private const int MaxSequence = 30;

    internal sealed record PlannedApproval(
        long Id, long DocumentId, int PeriodKey, int SheetDefId, long? SheetCopyId, int TemplateId, int TemplateVersionId, string SheetCode, short? CopyOrdinal,
        DateTime? ApprovedAt, PeriodKind PeriodKind);

    /// <summary>The months of a sheet of one document in one year, bit m for month m.</summary>
    /// <param name="Open">Months the calculation writes: some page of the sheet is neither approved nor closed.</param>
    /// <param name="Working">Those of them that are not submitted either.</param>
    /// <param name="Approved">Months with an approved page.</param>
    /// <param name="Closed">Months closed for the document.</param>
    /// <param name="HasCopy">The document has a copy of the sheet; every month of it keeps its own cells.</param>
    private readonly record struct SheetMonths(int Open, int Working, int Approved, int Closed, bool HasCopy);

    /// <summary>The approved months a move will mark, with the sheets by the code of now.</summary>
    /// <param name="db">Context.</param>
    /// <param name="move">What the move changes.</param>
    /// <param name="ofProject">The approved sheets of its project (<see cref="ApprovedOfProjectAsync"/>).</param>
    /// <param name="monthCodes">Names of months in columns.</param>
    /// <param name="metadata">The versions of the template.</param>
    /// <param name="router">Router of the columns.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<ApprovedMonthToMark>> PlannedAsync(
        EcrDbContext db, ApprovedMarkQuestion move, IReadOnlyList<PlannedApproval> ofProject, MonthColumnCodes monthCodes, IMetadataCache metadata,
        IMonthColumnRouter? router, CancellationToken ct)
    {
        if (move.Calculated.Count + move.Emptied.Count + move.Results.Count + move.TypedGone.Count == 0)
        {
            return [];
        }

        // Those of the template, also in the months before the move: they may read a later one.
        var approvals = ofProject.Where(a => a.TemplateId == move.TemplateId && a.PeriodKey % 100 <= MaxSequence && !EndsWithMove(a, move)).ToList();
        if (approvals.Count == 0)
        {
            return [];
        }

        var forecast = new Forecast(db, move, monthCodes, metadata, router, approvals);
        await forecast.LoadAsync(ct).ConfigureAwait(false);
        var marked = new List<ApprovedMonthToMark>();
        foreach (var approval in approvals)
        {
            if (await forecast.MarksAsync(approval, ct).ConfigureAwait(false))
            {
                marked.Add(new ApprovedMonthToMark(approval.DocumentId, NameOf(approval.SheetCode, approval.CopyOrdinal), approval.PeriodKey));
            }
        }

        return marked;
    }

    /// <summary>The sheet, and of a copy its number.</summary>
    internal static string NameOf(string sheetCode, short? copyOrdinal)
        => copyOrdinal is { } copy ? string.Create(CultureInfo.InvariantCulture, $"{sheetCode} ({copy})") : sheetCode;

    /// <summary>The approval means nothing after the move: the target version has none.</summary>
    internal static bool EndsWithMove(PlannedApproval approval, ApprovedMarkQuestion move)
        => move.TargetHasNoApproval && approval.PeriodKey >= move.FromPeriodKey && approval.TemplateVersionId == move.SourceVersionId;

    /// <summary>The approved sheets of all documents of a project. One command.</summary>
    /// <remarks>
    /// ⛔ The states are sought by the document: without the hint the server read the approved sheets of every project, also for a project that has none.
    /// </remarks>
    /// <param name="db">Context.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<List<PlannedApproval>> ApprovedOfProjectAsync(EcrDbContext db, int projectId, CancellationToken ct)
        => (from document in db.Documents.AsNoTracking()
            where document.ProjectId == projectId
            join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
            join approval in db.ApprovalStates
                    .FromSqlRaw("SELECT x.* FROM wf.ApprovalState AS x WITH (FORCESEEK (IX_ApprovalState_Document (DocumentId)))")
                    .AsNoTracking()
                    .Where(a => a.Status == DocumentStatus.Approved)
                    .ExceptWorkflowNone(db)
                on document.Id equals approval.DocumentId
            join sheet in db.SheetDefs.AsNoTracking() on approval.SheetDefId equals sheet.Id
            join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
            select new PlannedApproval(
                approval.Id, approval.DocumentId, approval.PeriodKey, approval.SheetDefId, approval.SheetCopyId, version.TemplateId, sheet.TemplateVersionId,
                sheet.Code, db.DocumentSheets.Where(c => c.Id == approval.SheetCopyId).Select(c => (short?)c.CopyOrdinal).FirstOrDefault(),
                approval.ApprovedAt, project.PeriodKind))
            .ToListAsync(ct);

    /// <summary>The approvals of a project against what a move changes in it. Documents with the same open and approved months have one answer.</summary>
    private sealed class Forecast(
        EcrDbContext db, ApprovedMarkQuestion move, MonthColumnCodes monthCodes, IMetadataCache metadata, IMonthColumnRouter? router,
        List<PlannedApproval> approvals)
    {
        private readonly ScriptRuntimeStore _runtime = new(db);
        private readonly Dictionary<int, TemplateVersionSnapshot> _snapshots = [];
        private readonly Dictionary<int, FormulasOfVersion> _formulas = [];
        private readonly Dictionary<(int VersionId, bool HasCopies), VersionReads> _versions = [];
        private readonly Dictionary<(int VersionId, int ColumnDefId), int?> _own = [];
        private readonly Dictionary<(long DocumentId, int Year), (string Key, Dictionary<int, SheetMonths> Sheets, int Pass)> _months = [];
        private readonly Dictionary<string, ChangedMonths> _changes = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Months, int VersionId, int SheetDefId, bool IsCopy, int Month, string Late), bool> _answers = [];
        private readonly Dictionary<long, DateTime?> _since = [];
        private readonly HashSet<int> _typedGone = [.. move.TypedGone];
        private readonly ILookup<int, int> _late = move.Late.ToLookup(l => l.ColumnDefId, l => l.SheetDefId);
        private IReadOnlyList<MethodologyEdge> _edges = [];
        private Dictionary<int, DateTime?> _newerThan = [];
        private HashSet<int> _bound = [];
        private HashSet<long> _routed = [];
        private HashSet<long> _withCopies = [];
        private TemplateVersionSnapshot _target = null!;
        private Dictionary<int, TableDef> _tables = [];
        private Dictionary<int, (ColumnDef Column, TableDef Table)> _columns = [];
        private List<FormulaDependency> _dependencies = [];
        private Dictionary<int, FormulaDef> _live = [];
        private ILookup<int, MovedCells> _totals = Array.Empty<int>().ToLookup(i => i, _ => default(MovedCells));
        private List<MovedCells> _otherTotals = [];
        private YearTotals _yearTotals = null!;
        private Published? _published;
        private bool _monthly;

        public async Task LoadAsync(CancellationToken ct)
        {
            _target = await metadata.GetAsync(move.TargetVersionId, ct).ConfigureAwait(false);
            _tables = _target.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted).ToDictionary(t => t.Id);
            _columns = _tables.Values.SelectMany(t => t.Columns.Where(c => !c.IsDeleted).Select(c => (Column: c, Table: t))).ToDictionary(c => c.Column.Id);
            _live = _tables.Values.SelectMany(t => t.Formulas.Where(f => f is { IsDeleted: false, IsSnapshot: false })).ToDictionary(f => f.Id);
            var dependencies = await new TemplateVersionStore(db, metadata).ListFormulaDependenciesAsync(move.TargetVersionId, ct).ConfigureAwait(false);
            _yearTotals = YearTotals.Of(_target, dependencies);
            _dependencies =
            [
                .. dependencies
                    .Where(d => d.TableDefId is not null && d.FormulaDefId is { } formula && _live.ContainsKey(formula)),
            ];
            _monthly = approvals[0].PeriodKind == PeriodKind.Monthly;

            var documents = approvals.Select(a => a.DocumentId).Distinct().ToList();
            _routed = await SharedMonthColumns.RoutedAsync(router, documents, ct).ConfigureAwait(false);
            await LoadMonthsAsync(documents, ct).ConfigureAwait(false);

            var versions = approvals.Select(VersionOf).Append(move.TargetVersionId).Append(move.SourceVersionId).Distinct().ToList();
            _bound = await db.SheetDefs
                .AsNoTracking()
                .Where(s => versions.Contains(s.TemplateVersionId)
                            && db.TableDefs.Any(t => t.SheetDefId == s.Id && db.CalculationBindings.Any(b => b.IsActive && b.TableDefId == t.Id)))
                .Select(s => s.TemplateVersionId)
                .Distinct()
                .ToHashSetAsync(ct)
                .ConfigureAwait(false);
            if (_bound.Count > 0)
            {
                _edges = await _runtime.GetDependencyEdgesAsync(ct).ConfigureAwait(false);
            }

            foreach (var id in versions)
            {
                _snapshots[id] = await metadata.GetAsync(id, ct).ConfigureAwait(false);
                _formulas[id] = await FormulasOfAsync(db, id, _monthly, metadata, router, ct).ConfigureAwait(false);
            }

            await LoadTotalsAsync(ct).ConfigureAwait(false);

            // As LateColumns.IsOlder: an approval that is no later than one without the column has not got it either.
            _newerThan = _late.ToDictionary(l => l.Key, l => approvals.Where(a => l.Contains(SheetOf(a))).Max(a => a.ApprovedAt));
        }

        /// <summary>
        /// The columns that sums over another table fill, by that table: they are written without a formula. Those the version before did not have, or had with
        /// other settings, are another number by themselves. One command for both versions.
        /// </summary>
        private async Task LoadTotalsAsync(CancellationToken ct)
        {
            Dictionary<int, (int VersionId, string Path)> PathsOf(int versionId) => _snapshots[versionId].Sheets
                .Where(s => !s.IsDeleted)
                .SelectMany(s => s.Tables.Where(t => !t.IsDeleted).Select(t => (t.Id, Path: $"{s.Code}.{t.Code}")))
                .ToDictionary(t => t.Id, t => (versionId, t.Path));

            var paths = PathsOf(move.TargetVersionId);
            foreach (var (id, path) in PathsOf(move.SourceVersionId))
            {
                paths.TryAdd(id, path);
            }

            var ids = paths.Keys.ToList();
            var relations = await db.TableRelations
                .AsNoTracking()
                .Where(r => r.IsActive && r.RelationKind == TableRelationKind.Rollup && ids.Contains(r.SourceTableDefId))
                .Select(r => new { r.SourceTableDefId, r.TargetTableDefId, r.MapJson, r.MatchJson })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var totals = relations.Where(r => paths.ContainsKey(r.TargetTableDefId)).ToLookup(
                r => paths[r.TargetTableDefId].VersionId, r => (r.SourceTableDefId, r.TargetTableDefId, r.MapJson, r.MatchJson));
            var before = totals[move.SourceVersionId]
                .Select(r => (paths[r.SourceTableDefId].Path, paths[r.TargetTableDefId].Path, r.MapJson, r.MatchJson)).ToHashSet();
            var filled = new List<(int Source, MovedCells Into)>();
            foreach (var total in totals[move.TargetVersionId])
            {
                if (RelationSpecParser.ParseRollup(total.MapJson) is { IsOk: true, Value.TargetColumn: { } code }
                    && _tables[total.TargetTableDefId].Columns.FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, code, StringComparison.Ordinal))
                        is { } column)
                {
                    var into = new MovedCells(column.Id, null);
                    filled.Add((total.SourceTableDefId, into));
                    if (!before.Contains((paths[total.SourceTableDefId].Path, paths[total.TargetTableDefId].Path, total.MapJson, total.MatchJson)))
                    {
                        _otherTotals.Add(into);
                    }
                }
            }

            _totals = filled.ToLookup(t => t.Source, t => t.Into);
        }

        /// <summary>Whether the approved month gets a mark.</summary>
        public async Task<bool> MarksAsync(PlannedApproval approval, CancellationToken ct)
        {
            if (SheetOf(approval) == 0 || !_months.TryGetValue((approval.DocumentId, approval.PeriodKey / 100), out var months))
            {
                return false;
            }

            if (!_changes.TryGetValue(months.Key, out var changed))
            {
                _changes[months.Key] = changed = await SpreadAsync(approval.DocumentId, months.Sheets, months.Pass, ct).ConfigureAwait(false);
            }

            int[] late = [.. _late.Select(l => l.Key).Where(c => IsLate(approval, c)).Order()];
            var key = (months.Key, VersionOf(approval), SheetOf(approval), approval.SheetCopyId is not null, approval.PeriodKey % 100, string.Join(',', late));
            if (!_answers.TryGetValue(key, out var marks))
            {
                _answers[key] = marks = await ReadsAsync(approval, changed, [.. late], ct).ConfigureAwait(false);
            }

            return marks || await HasOtherVersionAsync(approval, ct).ConfigureAwait(false);
        }

        private bool Moves(PlannedApproval approval) => approval.PeriodKey >= move.FromPeriodKey && approval.TemplateVersionId == move.SourceVersionId;

        /// <summary>The version the month stands on after the move.</summary>
        private int VersionOf(PlannedApproval approval) => Moves(approval) ? move.TargetVersionId : approval.TemplateVersionId;

        /// <summary>Its sheet there; 0 - the version has none.</summary>
        private int SheetOf(PlannedApproval approval)
            => Moves(approval) ? move.Sheets.GetValueOrDefault(approval.SheetDefId) : approval.SheetDefId;

        private bool IsLate(PlannedApproval approval, int columnDefId)
            => (approval.SheetCopyId is null && _late[columnDefId].Contains(SheetOf(approval)))
               || (_target.YearLayout && approval.ApprovedAt <= _newerThan[columnDefId]);

        /// <summary>The open and the approved months of the sheets of each document. One command more, whatever the number of documents.</summary>
        private async Task LoadMonthsAsync(List<long> documents, CancellationToken ct)
        {
            var pages = await db.DocumentSheets
                .AsNoTracking()
                .Where(s => documents.Contains(s.DocumentId) && s.IsIncluded)
                .Join(db.SheetDefs, s => s.SheetDefId, d => d.Id, (s, d) => new { s.DocumentId, s.SheetDefId, d.Code, CopyId = s.CopyOfId == null ? (long?)null : s.Id })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            _withCopies = pages.Where(p => p.CopyId is not null).Select(p => p.DocumentId).ToHashSet();
            var byCode = _target.Sheets.Where(s => !s.IsDeleted).ToDictionary(s => s.Code, s => s.Id, StringComparer.Ordinal);
            var approved = approvals.Where(a => a.PeriodKey >= move.FromPeriodKey)
                .Select(a => (a.DocumentId, Sheet: SheetOf(a), a.SheetCopyId, a.PeriodKey)).ToHashSet();
            var submitted = move.Signed.Where(s => string.Equals(s.Status, nameof(DocumentStatus.Submitted), StringComparison.Ordinal))
                .Select(s => (s.DocumentId, Sheet: move.Sheets.GetValueOrDefault(s.SheetDefId), s.SheetCopyId, s.PeriodKey)).ToHashSet();
            var closed = move.Closed.Select(c => (c.DocumentId, c.PeriodKey.Value)).ToHashSet();
            var moved = move.PeriodKeys.Where(p => p >= move.FromPeriodKey && p % 100 <= MaxSequence).ToLookup(p => p / 100);
            var years = move.PeriodKeys.Select(p => p / 100).Distinct().ToList();
            foreach (var document in pages.GroupBy(p => p.DocumentId))
            {
                foreach (var year in years)
                {
                    var sheets = new Dictionary<int, SheetMonths>();
                    var pass = 0;
                    foreach (var page in document)
                    {
                        var sheet = move.Sheets.TryGetValue(page.SheetDefId, out var to) ? to : byCode.GetValueOrDefault(page.Code);
                        if (sheet == 0)
                        {
                            continue;
                        }

                        var (open, working, held, shut) = (0, 0, 0, 0);
                        foreach (var period in moved[year])
                        {
                            var bit = 1 << (period % 100);
                            var isClosed = closed.Contains((document.Key, period));
                            shut |= isClosed ? bit : 0;
                            if (approved.Contains((document.Key, sheet, page.CopyId, period)))
                            {
                                held |= bit;
                            }
                            else if (!isClosed)
                            {
                                open |= bit;
                                working |= submitted.Contains((document.Key, sheet, page.CopyId, period)) ? 0 : bit;
                            }
                        }

                        pass |= open;
                        var before = sheets.GetValueOrDefault(sheet);
                        sheets[sheet] = new SheetMonths(
                            before.Open | open, before.Working | working, before.Approved | held, before.Closed | shut,
                            before.HasCopy || page.CopyId is not null);
                    }

                    var key = string.Join(';', sheets.OrderBy(s => s.Key).Select(s => FormattableString.Invariant(
                        $"{s.Key}:{s.Value.Open}:{s.Value.Working}:{s.Value.Approved}:{s.Value.Closed}:{s.Value.HasCopy}")));
                    _months[(document.Key, year)] = (
                        FormattableString.Invariant($"{_routed.Contains(document.Key)}|{_withCopies.Contains(document.Key)}|{key}"), sheets, pass);
                }
            }
        }

        /// <summary>
        /// Everything that will hold another number: the cells the move changes, the formulas that read them, month by month as the calculation goes
        /// (<see cref="CrossPeriodReaders"/>), and the columns the methodologies fill from them (<see cref="ReachAsync"/>).
        /// </summary>
        private async Task<ChangedMonths> SpreadAsync(long documentId, Dictionary<int, SheetMonths> sheets, int pass, CancellationToken ct)
        {
            var changed = new ChangedMonths(_columns, sheets, pass, _target.YearLayout && _monthly, FirstMonth(), _yearTotals);
            foreach (var cell in move.Calculated.Concat(_otherTotals))
            {
                changed.Calculate(cell, ~0, ~0);
            }

            foreach (var cell in move.Emptied)
            {
                changed.Empty(cell);
            }

            foreach (var column in move.Results)
            {
                changed.Show(column);
            }

            var readers = _dependencies.ToLookup(d => d.TableDefId!.Value);
            while (true)
            {
                while (changed.Next() is { } cell)
                {
                    var source = _columns[cell.ColumnDefId].Table;
                    var sameMonth = changed.MonthsOfReader(cell, dependency: null);
                    foreach (var total in _totals[source.Id])
                    {
                        var (inMonths, held) = changed.MonthsInto(total.ColumnDefId, source, sameMonth);
                        changed.Calculate(total, inMonths, held);
                    }

                    foreach (var read in readers[source.Id].Where(d => d.ReadsColumn(cell.ColumnDefId)
                                                                       && (d.RowKey is null || cell.RowKey is null || d.RowKey == cell.RowKey)))
                    {
                        var formula = _live[read.FormulaDefId!.Value];
                        var table = _tables[formula.TableDefId];
                        var ownRow = read is { RowKey: null, FilterJson: null } && table.Id == source.Id;
                        var row = FormulaOutputs.RowKeyOf(table, formula) ?? (ownRow ? cell.RowKey : null);
                        var months = changed.MonthsOfReader(cell, read);
                        foreach (var column in table.Columns.Where(c => !c.IsDeleted && (formula.ColumnDefId is null || formula.ColumnDefId == c.Id)))
                        {
                            var (written, kept) = changed.MonthsInto(column.Id, source, months);
                            changed.Calculate(new MovedCells(column.Id, row), written, kept);
                        }
                    }
                }

                if (!_bound.Contains(move.TargetVersionId))
                {
                    return changed;
                }

                var version = await ReadsOfAsync(move.TargetVersionId, documentId, ct).ConfigureAwait(false);
                await LoadReadersOfMonthsAsync(move.TargetVersionId, version, ct).ConfigureAwait(false);
                var reach = await ReachAsync(_runtime, _edges, version, [.. changed.Written.Keys.Select(c => c.ColumnDefId)], ct).ConfigureAwait(false);
                foreach (var column in reach?.Columns ?? [])
                {
                    changed.Show(column.Id);
                }

                if (!changed.HasNext)
                {
                    return changed;
                }
            }
        }

        private int FirstMonth() => move.PeriodKeys.Count == 0 ? 1 : move.PeriodKeys.Min(p => p % 100);

        /// <summary>What a version reads. Of a document with a copy of a sheet every number counts in every month, as where the document is not known.</summary>
        private async Task<VersionReads> ReadsOfAsync(int versionId, long documentId, CancellationToken ct)
        {
            var hasCopies = _withCopies.Contains(documentId);
            if (!_versions.TryGetValue((versionId, hasCopies), out var version))
            {
                _versions[(versionId, hasCopies)] = version = _bound.Contains(versionId)
                    ? await VersionAsync(db, versionId, hasCopies ? null : documentId, monthCodes, _edges, ct).ConfigureAwait(false)
                    : StructureOf(_snapshots[versionId]);
            }

            return version;
        }

        /// <summary>The column in the version of an approved month, by the rule of the calculation (<see cref="VersionCounterpart"/>).</summary>
        private int? OwnColumn(int versionId, int columnDefId)
        {
            if (versionId == move.TargetVersionId)
            {
                return columnDefId;
            }

            if (!_own.TryGetValue((versionId, columnDefId), out var own))
            {
                own = move.Columns.TryGetValue(columnDefId, out var before) ? before : null;
                if (own is { } column && versionId != move.SourceVersionId)
                {
                    var source = _snapshots[move.SourceVersionId];
                    own = source.ColumnsById.TryGetValue(column, out var found)
                          && VersionCounterpart.Of(source, found.TableDefId, _snapshots[versionId], (NoRenames, NoRenames)) is { } counterpart
                          && counterpart.Columns.TryGetValue(column, out var older)
                        ? older
                        : null;
                }

                _own[(versionId, columnDefId)] = own;
            }

            return own;
        }

        private async Task<bool> ReadsAsync(PlannedApproval approval, ChangedMonths changed, HashSet<int> late, CancellationToken ct)
        {
            var (versionId, sheet, month) = (VersionOf(approval), SheetOf(approval), approval.PeriodKey % 100);
            if (Moves(approval) && changed.Kept.Any(c => (c.Value & (1 << month)) != 0 && !late.Contains(c.Key.ColumnDefId)
                                                         && _columns[c.Key.ColumnDefId].Table.SheetDefId == sheet))
            {
                return true;
            }

            var page = new ReaderPage(month, approval.SheetCopyId is not null, _routed.Contains(approval.DocumentId));
            var written = changed.Written.Where(c => !late.Contains(c.Key.ColumnDefId))
                .Select(c => (Own: OwnColumn(versionId, c.Key.ColumnDefId), c.Key.ColumnDefId, c.Key.RowKey, Months: c.Value))
                .Where(c => c.Own is not null)
                .Select(c => (c.Own, c.ColumnDefId, c.RowKey, c.Months, ByMonth: TableByMonth(versionId, c.Own!.Value, c.ColumnDefId) is not null))
                .ToList();
            foreach (var cell in written)
            {
                if (_formulas[versionId].Of(sheet, cell.Own!.Value) is { } read
                    && (Reads(read, page, typed: false, cell.Months, cell.RowKey, cell.ByMonth)
                        || (_typedGone.Contains(cell.ColumnDefId) && Reads(read, page, typed: true, cell.Months, cell.RowKey, cell.ByMonth))))
                {
                    return true;
                }
            }

            // No methodology calculates a copy.
            return approval.SheetCopyId is null && _bound.Contains(versionId)
                   && await ReadsByMethodologyAsync(approval, versionId, sheet, month, [.. written.Select(c => (c.Own!.Value, c.ColumnDefId, c.Months))], ct)
                       .ConfigureAwait(false);
        }

        private static bool Reads(ColumnRead read, ReaderPage page, bool typed, int months, string? rowKey, bool byMonth)
            => (read.Months(page, typed, byMonth) & months) != 0
               && (rowKey is null || read.RowsOf(page, typed, byMonth) is not { } rows || rows.Contains(rowKey));

        /// <summary>
        /// The table of a changed column in the version of an approved month, if each month has rows of its own in it both there and in the version the change is
        /// made in (<see cref="KeepsRowsByMonth"/>, as <see cref="SameColumns.ByMonth"/>); <c>null</c> - otherwise.
        /// </summary>
        private TableDef? TableByMonth(int versionId, int own, int columnDefId)
            => KeepsRowsByMonth(_columns[columnDefId].Table, _target.YearLayout)
               && _snapshots[versionId].ColumnsById.TryGetValue(own, out var column)
               && _snapshots[versionId].Sheets.SelectMany(s => s.Tables).First(t => t.Id == column.TableDefId) is var table
               && KeepsRowsByMonth(table, _snapshots[versionId].YearLayout)
                ? table
                : null;

        /// <summary>
        /// Where a table has rows of each month, every changed column is asked for by itself. All tables and scripts are asked for at once before that, else each
        /// of them would cost commands of its own.
        /// </summary>
        private async Task LoadReadersOfMonthsAsync(int versionId, VersionReads version, CancellationToken ct)
        {
            if (version.Tables.Exists(t => KeepsRowsByMonth(t, _snapshots[versionId].YearLayout)))
            {
                await LoadReadersAsync(_runtime, version, ct).ConfigureAwait(false);
            }
        }

        /// <summary>As the comparison after the move: an earlier month, another sheet of the same one, rows of other months, a later month the script may name.</summary>
        private async Task<bool> ReadsByMethodologyAsync(
            PlannedApproval approval, int versionId, int sheet, int month, List<(int Column, int ColumnDefId, int Months)> written, CancellationToken ct)
        {
            var version = await ReadsOfAsync(versionId, approval.DocumentId, ct).ConfigureAwait(false);
            var ownTables = version.Tables.Where(t => t.SheetDefId == sheet).Select(t => t.Id).ToHashSet();
            var tables = version.Columns.ToDictionary(c => c.Id, c => c.TableDefId);
            var now = 1 << month;
            var target = TargetOf(approval, versionId, sheet, null);
            var known = new List<(int Column, int Months)>();
            await LoadReadersOfMonthsAsync(versionId, version, ct).ConfigureAwait(false);

            // By column: a table with a formula for each row has a cell for each, and a script takes the column.
            foreach (var cells in written.Where(c => tables.ContainsKey(c.Column)).GroupBy(c => c.Column))
            {
                var months = cells.Aggregate(0, (all, cell) => all | cell.Months);
                var table = (months & ~now) != 0 ? TableByMonth(versionId, cells.Key, cells.First().ColumnDefId) : null;

                // A row that only its own month has: the number counts where that month is the approved one.
                var ownMonth = table is not null
                               && !await SeesOtherMonthsAsync(_runtime, _edges, version, _formulas[versionId], target, table, [cells.Key], ct).ConfigureAwait(false);
                known.Add((cells.Key, ownMonth ? months & now : months));
            }

            var before = known.Where(c => (c.Months & (now - 1)) != 0 || ((c.Months & now) != 0 && !ownTables.Contains(tables[c.Column])))
                .Select(c => c.Column).ToHashSet();
            if (before.Count > 0
                && await ReadsChangedAsync(_runtime, _edges, version, sheet, version.MonthThatCounts(sheet, approval.PeriodKey), before, ct).ConfigureAwait(false))
            {
                return true;
            }

            var rows = known.Where(c => (c.Months & now) != 0 && ownTables.Contains(tables[c.Column]) && version.TablesWithRowMonths.Contains(tables[c.Column]))
                .Select(c => c.Column).ToHashSet();
            if (rows.Count > 0 && await ReadsRowsAsync(_runtime, _edges, version, sheet, rows, ct).ConfigureAwait(false))
            {
                return true;
            }

            foreach (var (column, months) in known.Where(c => c.Months >> (month + 1) != 0))
            {
                if ((await LaterAsync(db, _runtime, _edges, version, target, column, ct).ConfigureAwait(false) & months) != 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static Target TargetOf(PlannedApproval approval, int versionId, int sheet, DateTime? since)
            => new(
                approval.PeriodKey, sheet, approval.SheetCopyId, versionId, since ?? DateTime.MinValue, since ?? DateTime.MinValue, OtherMonths: true,
                approval.ApprovedAt);

        /// <summary>
        /// A column of the new version is bound to a methodology whose version for the month was published after the approval; with the old binding the
        /// month had no such mark. Asked only when a move changes a binding.
        /// </summary>
        private async Task<bool> HasOtherVersionAsync(PlannedApproval approval, CancellationToken ct)
        {
            if (move.Results.Count == 0 || approval.SheetCopyId is not null || !Moves(approval) || !_bound.Contains(move.TargetVersionId))
            {
                return false;
            }

            var after = await ReadsOfAsync(move.TargetVersionId, approval.DocumentId, ct).ConfigureAwait(false);
            var before = await ReadsOfAsync(move.SourceVersionId, approval.DocumentId, ct).ConfigureAwait(false);
            if (_published is null)
            {
                _published = await VersionsAsync(
                        db, approval.DocumentId, [.. approvals.Where(Moves).Select(a => TargetOf(a, move.TargetVersionId, SheetOf(a), null))],
                        new Dictionary<int, VersionReads> { [move.TargetVersionId] = after, [move.SourceVersionId] = before }, ct)
                    .ConfigureAwait(false);
                foreach (var moment in await ApprovedNumbersMoment.OfProject(db, move.ProjectId).ToListAsync(ct).ConfigureAwait(false))
                {
                    _since[moment.Id] = moment.Since;
                }
            }

            var since = _since.GetValueOrDefault(approval.Id);
            var had = _published.Of(TargetOf(approval, move.SourceVersionId, approval.SheetDefId, since), before).Select(v => v.MethodologyId).ToHashSet();
            return _published.Of(TargetOf(approval, move.TargetVersionId, SheetOf(approval), since), after).Any(v => !had.Contains(v.MethodologyId));
        }

        private static readonly IReadOnlyDictionary<int, int> NoRenames = new Dictionary<int, int>();
    }

    /// <summary>In which months which cells will hold another number, bit m for the month m their record is of.</summary>
    /// <param name="columns">Columns of the target version.</param>
    /// <param name="sheets">Open and approved months of its sheets in the document.</param>
    /// <param name="pass">Months a calculation runs over: some sheet of them is open.</param>
    /// <param name="ofYear">One table for the year.</param>
    /// <param name="first">The month that keeps the columns of no month then.</param>
    /// <param name="totals">Its totals of the year: they follow the open months and mark no approved one.</param>
    private sealed class ChangedMonths(
        Dictionary<int, (ColumnDef Column, TableDef Table)> columns, Dictionary<int, SheetMonths> sheets, int pass, bool ofYear, int first,
        YearTotals totals)
    {
        private readonly Queue<MovedCells> _next = new();

        /// <summary>Cells that are written.</summary>
        public Dictionary<MovedCells, int> Written { get; } = [];

        /// <summary>Cells of approved months that would be another number today, where a calculation runs over the month.</summary>
        public Dictionary<MovedCells, int> Kept { get; } = [];

        public bool HasNext => _next.Count > 0;

        public MovedCells? Next() => _next.TryDequeue(out var cell) ? cell : null;

        /// <summary>A formula gives the cell another number.</summary>
        /// <param name="cell">Cell.</param>
        /// <param name="written">Months of which a written number changed it.</param>
        /// <param name="kept">Months of which it would change in an approved sheet.</param>
        public void Calculate(MovedCells cell, int written, int kept)
        {
            if (!columns.TryGetValue(cell.ColumnDefId, out var at) || !sheets.TryGetValue(at.Table.SheetDefId, out var months))
            {
                return;
            }

            // What all months share stays while one of them is approved (SharedNumberLocks): it would be another number today, in the month that keeps it.
            var isShared = IsShared(at, months);
            var isTotal = isShared && totals.IsRead(cell.ColumnDefId, cell.RowKey);
            var isKept = isShared && !isTotal && months.Approved != 0;
            Add(Written, cell, isKept ? 0 : RecordsOf(at, months, months.Open & written));
            if (isTotal)
            {
                return;
            }

            Add(Kept, cell, isKept ? pass & (1 << first) & ((written | kept) == 0 ? 0 : ~0) : RecordsOf(at, months, months.Approved & pass & kept));
        }

        /// <summary>The number of the cell goes: only where nobody has signed it.</summary>
        public void Empty(MovedCells cell)
        {
            // What all months share stays while one of them is signed or closed.
            if (columns.TryGetValue(cell.ColumnDefId, out var at) && sheets.TryGetValue(at.Table.SheetDefId, out var months)
                && (!IsShared(at, months) || ((months.Approved | months.Closed) == 0 && months.Working == months.Open)))
            {
                Add(Written, cell, RecordsOf(at, months, months.Working));
            }
        }

        /// <summary>The column shows another result of a methodology; an approved sheet keeps the ones it was approved with.</summary>
        public void Show(int columnDefId)
        {
            if (columns.TryGetValue(columnDefId, out var at) && sheets.TryGetValue(at.Table.SheetDefId, out var months))
            {
                Add(Written, new MovedCells(columnDefId, null), RecordsOf(at, months, months.Open));
            }
        }

        /// <summary>The months in which a formula that reads the cell gives another number: with what is written, and with what an approved month would hold.</summary>
        /// <param name="cell">The cell.</param>
        /// <param name="dependency">How the formula reads it; <c>null</c> - a sum of its own month.</param>
        public (int Written, int Kept) MonthsOfReader(MovedCells cell, FormulaDependency? dependency)
        {
            var (written, kept) = (Written.GetValueOrDefault(cell), Kept.GetValueOrDefault(cell));
            var oneForAll = ofYear && !KeepsRowsByMonth(columns[cell.ColumnDefId].Table, ofYear);
            if (dependency?.PeriodOffset is null or 0)
            {
                // A year table shows all months on every page, and the months of its columns are told apart by the columns.
                var months = oneForAll && written != 0 ? ~0 : written;
                return (months, months | kept);
            }

            if (oneForAll)
            {
                return written != 0 ? (~0, ~0) : (0, 0);
            }

            var readers = 0;
            for (var reader = 1; reader <= MaxSequence; reader++)
            {
                for (var source = 1; source <= MaxSequence; source++)
                {
                    if ((written & (1 << source)) != 0 && CrossPeriodReaders.ReadsOtherMonth(dependency.DependsOnKind, dependency.PeriodOffset, reader, source))
                    {
                        readers |= 1 << reader;
                    }
                }
            }

            return (readers, readers);
        }

        /// <summary>
        /// The months of <see cref="MonthsOfReader"/> for a column that is filled. What all months share is calculated with the first month alone, so of a table
        /// where each month has rows of its own it takes the rows of the first one: it is another number if those are, and then in every month.
        /// </summary>
        /// <param name="columnDefId">The column that is filled.</param>
        /// <param name="source">The table that is read.</param>
        /// <param name="months">The months.</param>
        public (int Written, int Kept) MonthsInto(int columnDefId, TableDef source, (int Written, int Kept) months)
        {
            if (!KeepsRowsByMonth(source, ofYear) || !columns.TryGetValue(columnDefId, out var at)
                || at.Column.IsMonthColumn || KeepsRowsByMonth(at.Table, ofYear))
            {
                return months;
            }

            // A copy of the sheet has the number in every month.
            var hasCopy = sheets.GetValueOrDefault(at.Table.SheetDefId).HasCopy;
            int Into(int inMonths) => (inMonths & (1 << first)) != 0 ? ~0 : hasCopy ? inMonths : 0;
            return (Into(months.Written), Into(months.Kept));
        }

        /// <summary>All months of the year have one number in the cell.</summary>
        private bool IsShared((ColumnDef Column, TableDef Table) at, SheetMonths months)
            => ofYear && !months.HasCopy && !at.Column.IsMonthColumn && !KeepsRowsByMonth(at.Table, ofYear);

        /// <summary>
        /// The months whose records name the cell: in a year a column of a month belongs to that month, one of no month to the first. Where each month has rows of
        /// its own, every number is of the month it stands in.
        /// </summary>
        private int RecordsOf((ColumnDef Column, TableDef Table) at, SheetMonths months, int inMonths)
        {
            var byMonth = !ofYear || KeepsRowsByMonth(at.Table, ofYear);
            var ofPages = byMonth || months.HasCopy ? inMonths : 0;
            if (byMonth || inMonths == 0)
            {
                return ofPages;
            }

            return ofPages | (at.Column is { IsMonthColumn: true, MonthNumber: { } month } ? inMonths & (1 << month) : 1 << first);
        }

        private void Add(Dictionary<MovedCells, int> to, MovedCells cell, int months)
        {
            var before = to.GetValueOrDefault(cell);
            if ((before | months) == before || (cell.RowKey is not null && (months & ~to.GetValueOrDefault(new MovedCells(cell.ColumnDefId, null))) == 0))
            {
                return;
            }

            to[cell] = before | months;
            _next.Enqueue(cell);
        }
    }
}
