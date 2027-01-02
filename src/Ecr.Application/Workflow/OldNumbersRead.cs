// src/Ecr.Application/Workflow/OldNumbersRead.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Expressions.Binding;

namespace Ecr.Application.Workflow;

/// <summary>
/// Whether the formulas of a sheet read a stored number that is not worked out from today's data: a formula of another sheet, or of another
/// month, whose registry changed since, which reads the header of the document or the name of its sheet that changed since, or the job of whose sheet was lost.
/// A submission calculates the formulas of its own sheet and month and reads
/// everything else as it is stored, so such a number would be submitted.
/// </summary>
/// <remarks>
/// <para>
/// One object per document and month. What is old is worked out once for all sheets: the freshness of the months in one command, and only when
/// a sheet reads something elsewhere; the formulas that read the changed registries in one more, and only when some changed. Then the readers of
/// the old numbers are followed through the graph of the version, which comes from the cache.
/// </para>
/// <para>
/// A number that nobody can make new does not count, and nothing is looked for behind it: that of an approved sheet, of a sheet the document does not have, of a
/// month that no recalculation may write. Nor does a cause older than the submission of its sheet: the submission has calculated the formulas anew,
/// without a run. The same goes for a run that is known to have calculated the sheet. What read them before is old none the less, and so on from reader to
/// reader.
/// </para>
/// <para>
/// In a year layout the column says in which month a number is kept and calculated: that of a month in its own, any other in the first month of the
/// year (<see cref="IMonthColumnRouter"/>). The other months show it and submit it, so an old one counts for each of them, its own sheet included.
/// A number of the year that is made of months follows the open ones although the first month is approved
/// (<see cref="SheetWriteRule.KeepsShared"/>), so it counts too. Whether the approval keeps this very one the recalculation finds out: it records that it
/// has calculated them (<see cref="NumbersSince.OfYear"/>), and what is left then is kept.
/// </para>
/// <para>
/// ⛔ Only numbers of formulas are followed. A formula does not get the result of a methodology: it is not stored in the cell. A methodology that reads one
/// is asked by <see cref="SubmitBlockChecks"/>.
/// </para>
/// </remarks>
/// <param name="methodologies">Freshness of the months.</param>
/// <param name="versions">Formula graph and the registries of the formulas.</param>
/// <param name="snapshot">Structure of the version.</param>
/// <param name="templateVersionId">Version.</param>
/// <param name="documentId">Document.</param>
/// <param name="periodKey">Month.</param>
/// <param name="periods">States of the other months; <c>null</c> - all may be recalculated (test factories).</param>
/// <param name="yearLayout">The months of the document are columns of one table; without <paramref name="periods"/> only the month itself is asked.</param>
/// <param name="asked">The state of the month asked with the whole document, when the caller has it already.</param>
/// <param name="workflow">When the sheets were submitted; <c>null</c> - not known, only a recalculation makes a number new (test factories).</param>
/// <param name="readerCopy">The copy of a sheet whose numbers are asked about: the original being submitted or approved says nothing about it.</param>
/// <param name="known">State of the months asked with the whole document, when the caller has several; read here unless it has all that are needed.</param>
public sealed class OldNumbersRead(
    IMethodologyStore methodologies, ITemplateVersionStore versions, TemplateVersionSnapshot snapshot, int templateVersionId,
    long documentId, int periodKey, IPeriodStore? periods = null, bool yearLayout = false, CalculationFreshness? asked = null,
    IWorkflowStore? workflow = null, (int SheetDefId, long SheetCopyId)? readerCopy = null,
    IReadOnlyDictionary<int, CalculationFreshness>? known = null)
{
    /// <summary>A formula reads only months of its own year.</summary>
    private const int MonthsOfYear = 12;

    /// <summary>In <see cref="_monthOfColumn"/>: the column is of no month, the first one of the year keeps it.</summary>
    private const int FirstMonth = 0;

    /// <summary>Why the numbers are old.</summary>
    /// <param name="Lost">Sheets whose formulas were not worked out after an edit, by month, and when that was found.</param>
    /// <param name="Formulas">Formulas that read a changed registry.</param>
    /// <param name="Codes">The registries that changed; a formula may read only some of them.</param>
    /// <param name="Changed">
    /// Sheets with formulas that read the header of the document or the name of their sheet, by month, when that changed, and which of the two it was: the
    /// origin of its mark.
    /// </param>
    public sealed record Causes(
        IReadOnlyList<(int SheetDefId, int Month, DateTime At)> Lost, IReadOnlyCollection<int> Formulas, IReadOnlyCollection<string> Codes,
        IReadOnlyList<(int SheetDefId, int Month, DateTime At, string Cause)> Changed)
    {
        /// <summary>No old number is read.</summary>
        public static readonly Causes None = new([], [], [], []);
    }

    /// <summary>When the lost jobs of a sheet were found, by month.</summary>
    private readonly Dictionary<(int SheetDefId, int Month), DateTime> _lost = [];

    /// <summary>When a registry the formula reads changed, by month.</summary>
    private readonly Dictionary<(int FormulaId, int Month), DateTime> _ofRegistries = [];

    /// <summary>
    /// The formulas that read the header of the document. The change of it marks every sheet, so the mark alone would hold sheets that read nothing of it.
    /// </summary>
    private HashSet<int> _readHeader = [];

    /// <summary>When the name of a sheet changed that its formulas show, by month.</summary>
    private readonly Dictionary<(int SheetDefId, int Month), DateTime> _renamed = [];

    /// <summary>
    /// The formulas that a submission or a run has calculated anew after a change, by month, and since when the number is new. Whoever read it before that
    /// moment is old. After several changes the latest moment.
    /// </summary>
    private readonly Dictionary<(int FormulaId, int Month), DateTime> _renewed = [];
    private Dictionary<int, CalculationFreshness> _known = [];
    private IReadOnlyDictionary<(int SheetDefId, int Month), SubmissionMoments> _submitted =
        new Dictionary<(int SheetDefId, int Month), SubmissionMoments>();
    private string[] _codes = [];
    private ILookup<int, Node>? _formulasByTable;
    private ILookup<int, Source>? _reads;
    private IReadOnlyList<FormulaDependency> _dependencies = [];
    private SharedNumberKinds? _kinds;
    private readonly Dictionary<(int TableDefId, int? ColumnDefId), Node[]> _formulasOfSource = [];
    private Dictionary<(int FormulaId, int Month), long>? _old;
    private CalculationFreshness? _here;
    private readonly Dictionary<int, CalculationFreshness> _whole = [];
    private List<int> _months = [];

    /// <summary>Year layout: the states of its months, the months there are, and the number of the month each column of a table of the year is of.</summary>
    private IReadOnlyDictionary<int, Domain.Enums.PeriodState?>? _states;
    private List<int> _yearMonths = [];
    private Dictionary<int, int> _monthOfColumn = [];

    /// <summary>Year layout: the tables with a column of the year that takes a number; the formula of a row, which names no column, fills it too.</summary>
    private HashSet<int> _tablesOfYear = [];

    /// <summary>
    /// Year layout: the months of the rows a formula fills in a table whose rows are the months. Such a table is kept in the first month, and the row of
    /// an open month is calculated there although the first month is approved (G19).
    /// </summary>
    private Dictionary<int, List<int>> _rowMonths = [];

    /// <summary>The months to be recalculated before the sheet holds no old number; empty - it reads none, or it is approved and keeps its numbers.</summary>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<int>> MonthsBehindAsync(int sheetDefId, CancellationToken ct)
    {
        var elsewhere = await ReadElsewhereAsync(sheetDefId, ct).ConfigureAwait(false);
        if (elsewhere.Count == 0)
        {
            return [];
        }

        var old = _old ??= await OldAsync(ct).ConfigureAwait(false);
        if (LeftOut(_here, periodKey, sheetDefId))
        {
            return [];
        }

        var behind = elsewhere.Aggregate(0L, (months, node) => months | old.GetValueOrDefault((node.Formula.FormulaId, node.Month)));
        return [.. _months.Where((_, i) => (behind & (1L << i)) != 0)];
    }

    /// <summary>
    /// Why the numbers of a submitted sheet are old, for the person who approves. Nothing calculates the sheet any more, so its own formulas count too:
    /// what changed after its submission, wherever it is read.
    /// </summary>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<Causes> CausesAsync(int sheetDefId, CancellationToken ct)
    {
        var elsewhere = await ReadElsewhereAsync(sheetDefId, ct).ConfigureAwait(false);
        var own = OwnNumbers(sheetDefId);
        var ownLost = own.Count > 0 && asked is not null && snapshot.Sheets.First(s => s.Id == sheetDefId).Tables.Any(t => asked.LostFormulaTables.ContainsKey(t.Id));
        var ownChanged = asked is not null
            && ((asked.HeaderChangedAt is not null && own.Exists(n => _readHeader.Contains(n.Formula.FormulaId)))
                || (asked.RenamedSheetTables.Count > 0 && own.Exists(n => n.Formula.ReadsSheetName)));
        if (elsewhere.Count == 0 && !ownLost && !ownChanged)
        {
            return Causes.None;
        }

        var old = _old ??= await OldAsync(ct).ConfigureAwait(false);
        var next = new Queue<(Node Formula, int Month)>(own.Where(n => old.ContainsKey((n.Formula.FormulaId, n.Month))));
        if (next.Count == 0)
        {
            return Causes.None;
        }

        var seen = new HashSet<(int FormulaId, int Month)>();
        var lost = new HashSet<(int SheetDefId, int Month)>();
        var changed = new HashSet<(int SheetDefId, int Month, DateTime At, string Cause)>();
        var formulas = new SortedSet<int>();
        var followed = new HashSet<(Source Read, int Month, int? SubmittedSheet)>();
        while (next.TryDequeue(out var node))
        {
            var id = (node.Formula.FormulaId, node.Month);
            if (!seen.Add(id))
            {
                continue;
            }

            // A renewed number is a cause for its reader only: the reader was calculated before it.
            var isOld = old.ContainsKey(id);
            var sheet = (node.Formula.SheetDefId, node.Month);
            if (_lost.TryGetValue(sheet, out var foundAt) && !(isOld && HasSeen(sheet, foundAt)))
            {
                lost.Add(sheet);
            }

            if (_ofRegistries.TryGetValue(id, out var changedAt) && !(isOld && HasSeen(sheet, changedAt)))
            {
                formulas.Add(node.Formula.FormulaId);
            }

            changed.UnionWith(ChangesRead(node.Formula, node.Month).Where(c => !(isOld && HasSeen(sheet, c.At)))
                .Select(c => (node.Formula.SheetDefId, node.Month, c.At, c.Cause)));

            // The formulas of the rows read the same columns. What is followed depends on the reader only by since when its sheet is calculated.
            foreach (var read in _reads![node.Formula.FormulaId]
                         .Where(s => followed.Add((s, node.Month, isOld ? (int?)node.Formula.SheetDefId : null)))
                         .SelectMany(s => ReadBy(s, node.Month)))
            {
                var source = (read.Formula.FormulaId, read.Month);
                if (old.ContainsKey(source)
                    || (_renewed.TryGetValue(source, out var renewedAt) && !(isOld && NewSince(sheet, renewedAt, ofSource: true) is not null)))
                {
                    next.Enqueue(read);
                }
            }
        }

        return new Causes(
            [.. lost.OrderBy(l => l.Month).ThenBy(l => l.SheetDefId).Select(l => (l.SheetDefId, l.Month, _lost[l]))], [.. formulas], _codes,
            [.. changed.OrderBy(c => c.Month).ThenBy(c => c.SheetDefId).ThenBy(c => c.Cause, StringComparer.Ordinal)]);
    }

    /// <summary>What the formula reads that is no cell and no registry, and that changed after the month was last calculated.</summary>
    private IEnumerable<(DateTime At, string Cause)> ChangesRead(Node formula, int month)
    {
        if (_readHeader.Contains(formula.FormulaId) && _known.GetValueOrDefault(month)?.HeaderChangedAt is { } headerAt)
        {
            yield return (headerAt, CellChangeOrigins.HeaderChanged);
        }

        if (formula.ReadsSheetName && _renamed.TryGetValue((formula.SheetDefId, month), out var renamedAt))
        {
            yield return (renamedAt, CellChangeOrigins.SheetNameChanged);
        }
    }

    /// <summary>
    /// What the formulas of the sheet read of other sheets or months. All formulas of the sheet are calculated, so that is read directly by one of them.
    /// </summary>
    private async Task<List<(Node Formula, int Month)>> ReadElsewhereAsync(int sheetDefId, CancellationToken ct)
    {
        _formulasByTable ??= snapshot.Sheets
            .SelectMany(s => s.Tables.Where(t => !t.IsDeleted)
                .SelectMany(t => t.Formulas.Where(f => !f.IsDeleted).Select(f => new Node(f.Id, t.Id, f.ColumnDefId, s.Id, SheetDisplayNames.MayUse([f.Expression])))))
            .ToLookup(n => n.TableDefId);
        if (!_formulasByTable.SelectMany(t => t).Any(n => n.SheetDefId == sheetDefId))
        {
            return [];
        }

        if (_reads is null)
        {
            _dependencies = await versions.ListFormulaDependenciesAsync(templateVersionId, ct).ConfigureAwait(false) ?? [];
            _readHeader = [.. _dependencies.Where(d => d.DependsOnKind == DependencyExtractor.KindHeader).Select(d => d.FormulaDefId).OfType<int>()];
        }

        _reads ??= _dependencies
            .Where(d => d is { FormulaDefId: not null, TableDefId: not null }
                        && (d.DependsOnKind == DependencyExtractor.KindCell
                            || (!yearLayout && d.DependsOnKind is DependencyExtractor.KindCrossPeriod or DependencyExtractor.KindCrossPeriodAbsolute)))
            .Select(d => (FormulaId: d.FormulaDefId!.Value, Read: new Source(d.DependsOnKind, d.TableDefId!.Value, d.ColumnDefId, d.PeriodOffset)))
            .Distinct()
            .ToLookup(r => r.FormulaId, r => r.Read);
        await ReadYearAsync(ct).ConfigureAwait(false);

        // A number of the year is only shown in this month, and the submission does not calculate it.
        var own = OwnNumbers(sheetDefId);
        return
        [
            .. own.Where(n => n.Month == periodKey).SelectMany(n => _reads[n.Formula.FormulaId]).Distinct().SelectMany(s => ReadBy(s, periodKey)).Concat(own)
                .Where(r => r.Formula.SheetDefId != sheetDefId || r.Month != periodKey).Distinct(),
        ];
    }

    /// <summary>Which months the year has and which column is of which; one question, and nothing of another layout.</summary>
    private async Task ReadYearAsync(CancellationToken ct)
    {
        if (!yearLayout || periods is null || _states is not null)
        {
            return;
        }

        var before = periodKey / 100 * 100;
        _states = await periods.FindPeriodStatesAsync(documentId, [.. Enumerable.Range(before + 1, MonthsOfYear)], ct).ConfigureAwait(false);
        var months = _states.Where(s => s.Value is not null).Select(s => s.Key).Order().ToList();
        if (!months.Contains(periodKey))
        {
            return;
        }

        // A copy of a sheet keeps every number in its own month.
        _yearMonths = months;
        var tables = snapshot.Sheets.Where(s => s.Id != readerCopy?.SheetDefId).SelectMany(s => s.Tables)
            .Where(t => !t.IsDeleted && t.LayoutKind is Domain.Enums.TableLayoutKind.MonthsInColumns or Domain.Enums.TableLayoutKind.PerPeriodInstance)
            .ToList();
        _tablesOfYear = [.. tables.Where(t => t.Columns.Any(IsNumberOfYear)).Select(t => t.Id)];
        _monthOfColumn = tables
            .SelectMany(t => t.Columns)
            .Where(c => !c.IsMonthColumn || (c.MonthNumber is { } number && months.Contains(before + number)))
            .ToDictionary(c => c.Id, c => c.IsMonthColumn ? c.MonthNumber!.Value : FirstMonth);
        _rowMonths = tables.Where(RowMonths.Has)
            .SelectMany(t => t.Formulas.Where(f => !f.IsDeleted), (t, f) => (
                f.Id, Months: t.Rows.Where(r => !r.IsDeleted && (f.RowDefId is null || r.Id == f.RowDefId))
                    .Select(r => RowMonths.Of(snapshot, t.Id, r.RowKeyValue)).OfType<byte>().Select(m => before + m).Distinct().Where(months.Contains).ToList()))
            .Where(f => f.Months.Count > 0)
            .ToDictionary(f => f.Id, f => f.Months);
    }

    /// <summary>As <see cref="Recalculation.FormulaOutputs.TotalsOfRows"/>: a formula that names no column fills only those that take a number.</summary>
    private static bool IsNumberOfYear(ColumnDef column)
        => column is { IsDeleted: false, IsMonthColumn: false }
           && Recalculation.FormulaTargetTypes.Accepts(column.DataType, Ecr.Expressions.Ast.ExpressionValueType.Number);

    /// <summary>The month a number of the column is kept and calculated in, seen from a month.</summary>
    private int KeptIn(int? columnDefId, int month)
        => columnDefId is not { } column || !_monthOfColumn.TryGetValue(column, out var number) ? month
            : number == FirstMonth ? _yearMonths[0]
            : (month / 100 * 100) + number;

    /// <summary>The numbers a submission of the sheet in this month holds, each with the month it is kept in: its own and those of the year.</summary>
    /// <param name="sheetDefId">Sheet; <c>null</c> - every one.</param>
    private List<(Node Formula, int Month)> OwnNumbers(int? sheetDefId)
        =>
        [
            .. _formulasByTable!.SelectMany(t => t).Where(n => sheetDefId is null || n.SheetDefId == sheetDefId)
                .Select(n => (Formula: n, Month: KeptIn(n.ColumnDefId, periodKey)))
                .Where(n => n.Month == periodKey || _monthOfColumn[n.Formula.ColumnDefId!.Value] == FirstMonth),

            // The formula of a row fills the columns of this month and those of the year: the same formula, once in each month.
            .. _formulasByTable!.SelectMany(t => t)
                .Where(n => (sheetDefId is null || n.SheetDefId == sheetDefId)
                            && n.ColumnDefId is null && _tablesOfYear.Contains(n.TableDefId) && _yearMonths[0] != periodKey)
                .Select(n => (n, _yearMonths[0])),
        ];

    /// <summary>The formulas whose numbers are read there by a formula of the month, each with the month that keeps it.</summary>
    private IEnumerable<(Node Formula, int Month)> ReadBy(Source read, int month)
    {
        if (MonthOf(read, month) is not { } from)
        {
            return [];
        }

        var formulas = Formulas(read);
        Steps += formulas.Length;
        return formulas.Select(n => (n, KeptIn(read.ColumnDefId ?? n.ColumnDefId, from)));
    }

    /// <summary>The formulas whose stored number is old, by month, each with the months (bits of <see cref="_months"/>) that make it so.</summary>
    private async Task<Dictionary<(int FormulaId, int Month), long>> OldAsync(CancellationToken ct)
    {
        _months = MonthsThatMayBeRead();

        // An edit makes no number of a formula old: the formulas are worked out with it. So the state of a whole year is read only when something else did.
        // One month alone is asked at once, except in a year layout: there the small question answers for it too.
        var isKnown = known is not null && _months.TrueForAll(known.ContainsKey);
        var isAskedAtOnce = _months.Count == 1 && (asked is not null || _yearMonths.Count == 0);
        if (!isKnown && !isAskedAtOnce
            && await Documents.Issues.SheetMonthState.NoFormulaIsBehindAsync(methodologies, documentId, _months, ct).ConfigureAwait(false))
        {
            return [];
        }

        var freshness = _months.Count == 1
            ? new Dictionary<int, CalculationFreshness>
            {
                [periodKey] = asked ?? known?.GetValueOrDefault(periodKey) ?? await Documents.Issues.SheetMonthState
                    .FreshnessAsync(methodologies, documentId, periodKey, tableDefIds: null, ct).ConfigureAwait(false),
            }
            : isKnown ? known!
            : await Documents.Issues.SheetMonthState
                .FreshnessManyAsync(methodologies, documentId, _months, tableDefIds: null, ct).ConfigureAwait(false);
        _here = freshness.GetValueOrDefault(periodKey);
        foreach (var (month, state) in freshness)
        {
            _whole.TryAdd(month, state);
        }

        var states = _known = _months.Where(m => freshness.GetValueOrDefault(m) is not null).ToDictionary(m => m, m => WithWholeApproval(freshness[m]));
        var suspects = states.Where(m => m.Value.FormulaRegistries.Any(r => !r.IsKept) || m.Value.RegistriesBeforeSheetRun.Count > 0 || m.Value.LostFormulaTables.Count > 0
                                            || (m.Value.HeaderChangedAt is not null && _readHeader.Count > 0) || m.Value.RenamedSheetTables.Count > 0)
            .Select(m => m.Key).ToHashSet();
        if (suspects.Count == 0)
        {
            return [];
        }

        var frozen = await FrozenAsync(ct).ConfigureAwait(false);
        suspects.ExceptWith(frozen);
        if (suspects.Count == 0)
        {
            return [];
        }

        // One question for all months: with several registries a table may count as behind for one that it has not seen in another month only. Its own
        // recalculation takes that away.
        _codes = [.. suspects.SelectMany(m => states[m].FormulaRegistries.Where(r => !r.IsKept).Select(r => r.Code).Concat(states[m].RegistriesBeforeSheetRun))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var reading = _codes.Length == 0
            ? new Dictionary<int, DateTime>()
            : await versions.ListFormulasReadingRegistriesAsync(templateVersionId, _codes, ct).ConfigureAwait(false);
        await ReadSubmissionsAsync(ct).ConfigureAwait(false);
        var sheetOfTable = snapshot.Sheets.SelectMany(s => s.Tables.Select(t => (t.Id, SheetDefId: s.Id))).ToDictionary(t => t.Id, t => t.SheetDefId);

        var old = new Dictionary<(int FormulaId, int Month), long>();
        var next = new Queue<(Node Formula, int Month, DateTime? RenewedAt)>();
        foreach (var month in suspects)
        {
            // A month on another template version, after a move "from month", names tables of that version, and nothing here says which sheet they are of:
            // it may be any, as in TablesBehind. A recalculation of the month takes the mark away.
            // Of a renamed sheet only the formulas that show its name count (ChangesRead).
            foreach (var (marked, moments) in new[] { (states[month].LostFormulaTables, _lost), (states[month].RenamedSheetTables, _renamed) })
            {
                foreach (var (table, at) in marked)
                {
                    foreach (var sheet in sheetOfTable.TryGetValue(table, out var ofTable) ? [ofTable] : snapshot.Sheets.Select(s => s.Id))
                    {
                        moments[(sheet, month)] = moments.TryGetValue((sheet, month), out var foundBefore) && foundBefore > at ? foundBefore : at;
                    }
                }
            }

            // Only the tables that have not been calculated since: the month stays marked for an approved sheet whatever is calculated.
            var changed = TablesBehind(states[month], month, sheetOfTable);
            foreach (var formula in _formulasByTable!.SelectMany(t => t).Where(n => KeptIn(n.ColumnDefId, month) == month))
            {
                var bit = 1L << _months.IndexOf(month);
                if (NotCalculatedSince(changed, formula) && reading.TryGetValue(formula.FormulaId, out var changedAt))
                {
                    _ofRegistries[(formula.FormulaId, month)] = changedAt;
                    Add(formula, month, bit, changedAt, ofRegistry: true);
                }

                if (_lost.TryGetValue((formula.SheetDefId, month), out var foundAt))
                {
                    Add(formula, month, bit, foundAt);
                }

                foreach (var change in ChangesRead(formula, month))
                {
                    Add(formula, month, bit, change.At);
                }
            }
        }

        var byFormula = _formulasByTable!.SelectMany(t => t).ToDictionary(n => n.FormulaId);
        var readers = _reads!.SelectMany(r => r.Where(_ => byFormula.ContainsKey(r.Key)).Select(s => (Formula: byFormula[r.Key], Read: s)))
            .ToLookup(r => r.Read.TableDefId);

        // A reader names a column, not a row: the formulas of one column have the same readers, which are told once.
        var told = new Dictionary<(int TableDefId, int? ColumnDefId, int Month, DateTime? RenewedAt), long>();
        while (next.TryDequeue(out var read))
        {
            // What reads an old number is ended where that number is. A new one is no reason to go there: its reader is old in its own month.
            var months = read.RenewedAt is null ? old[(read.Formula.FormulaId, read.Month)] : 1L;
            var column = (read.Formula.TableDefId, read.Formula.ColumnDefId, read.Month, read.RenewedAt);
            var toldBefore = told.GetValueOrDefault(column);
            if ((toldBefore | months) == toldBefore)
            {
                continue;
            }

            told[column] = toldBefore | months;
            foreach (var reader in readers[read.Formula.TableDefId].Where(r => Reads(r.Read, read.Formula)))
            {
                foreach (var month in _months.Where(m => KeptIn(reader.Formula.ColumnDefId, m) == m && MonthOf(reader.Read, m) is { } asRead
                                                         && KeptIn(reader.Read.ColumnDefId ?? read.Formula.ColumnDefId, asRead) == read.Month))
                {
                    // Calculated with the new number, the reader is new itself, and what read it before is old. Of one sheet both are calculated at once.
                    var ofOwnSheet = reader.Formula.SheetDefId == read.Formula.SheetDefId && month == read.Month;
                    Add(reader.Formula, month, read.RenewedAt is null ? months : 1L << _months.IndexOf(month), read.RenewedAt, ofSource: true, ofOwnSheet);
                }
            }
        }

        return old;

        // `since`: when what the formula reads became new; `null` - it is old, so the formula is too, whenever it was calculated.
        // `ofSource`: what became new is the number of another formula, not a registry or a lost job; `ofOwnSheet`: one of the same sheet and month.
        // `ofRegistry`: a registry the formula itself reads. An approved number of the year doesn't follow it.
        void Add(Node formula, int month, long months, DateTime? since, bool ofSource = false, bool ofOwnSheet = false, bool ofRegistry = false)
        {
            if (frozen.Contains(month))
            {
                return;
            }

            var renewedAt = since is not { } at ? null : ofOwnSheet ? at : NewSince((formula.SheetDefId, month), at, ofSource);

            var followsOpenMonths = !ofRegistry && FollowsOpenMonths(formula, month);
            if (followsOpenMonths && renewedAt is null && since is { } changed
                && states.GetValueOrDefault(month)?.NumbersSince?.OfYear(formula.SheetDefId) is { } ofYear && ofYear >= changed)
            {
                renewedAt = ofYear;
            }

            if (renewedAt is null && !followsOpenMonths && since is { } unseen
                && states.GetValueOrDefault(month) is { } approvedIn && IsApproved(approvedIn, month, formula.SheetDefId))
            {
                renewedAt = MayHoldSince((formula.SheetDefId, month), unseen);
            }

            // An approved sheet keeps its number, but one calculated after the change and before the approval is new, and its readers may hold the old one.
            if (!followsOpenMonths && LeftOut(states.GetValueOrDefault(month), month, formula.SheetDefId)
                && (renewedAt is null || !IsApproved(states[month], month, formula.SheetDefId)))
            {
                return;
            }

            var id = (formula.FormulaId, month);
            if (renewedAt is { } moment)
            {
                if (!_renewed.TryGetValue(id, out var renewedBefore) || moment > renewedBefore)
                {
                    _renewed[id] = moment;
                    next.Enqueue((formula, month, moment));
                }

                return;
            }

            var before = old.GetValueOrDefault(id);
            if ((before | months) != before)
            {
                old[id] = before | months;
                next.Enqueue((formula, month, null));
            }
        }
    }

    /// <summary>
    /// The tables of the month that have not been calculated since a registry changed; (<c>null</c>, <c>null</c>) - it may be any. A month before
    /// "move from month" names tables of its own template version, and nothing here says which formula of this version stands for them. One of an
    /// approved sheet is passed over: it keeps its number, and no recalculation would ever take it off the list. After a run of one sheet it may be
    /// any too, whatever is approved: another sheet may hold what it read before that run.
    /// </summary>
    private HashSet<(int? TableDefId, long? SheetCopyId)> TablesBehind(CalculationFreshness month, int monthKey, Dictionary<int, int> sheetOfTable)
    {
        var tables = new HashSet<(int? TableDefId, long? SheetCopyId)>();
        if (month.RegistriesBeforeSheetRun.Count > 0)
        {
            tables.Add((null, null));
        }

        // A number kept for an approved month is no old number of this month: nobody could renew it (owner: a kept number is a warning).
        foreach (var left in month.FormulaRegistries.Where(r => !r.IsKept))
        {
            if (left.TableDefId is { } table && sheetOfTable.ContainsKey(table))
            {
                tables.Add((table, left.SheetCopyId));
            }
            else if (left.SheetCopyId is { } copy
                ? readerCopy is { } asks && copy == asks.SheetCopyId && !IsApproved(month, monthKey, asks.SheetDefId)
                : left.SheetDefId is not { } sheet || !month.ApprovedSheets.Contains(sheet))
            {
                tables.Add((null, null));
            }
        }

        return tables;
    }

    /// <summary>
    /// Whether the numbers of the formula that are read are among those not calculated since a registry changed. The original is read, and of the
    /// copy that is asked about its own sheet. Where no table is known every formula that reads the registry counts.
    /// </summary>
    private bool NotCalculatedSince(HashSet<(int? TableDefId, long? SheetCopyId)> changed, Node formula)
        => changed.Contains((null, null))
           || changed.Contains((formula.TableDefId, formula.SheetDefId == readerCopy?.SheetDefId ? readerCopy?.SheetCopyId : null));

    /// <summary>
    /// The one rule: since when the formulas of the sheet in the month are calculated with what changed at that moment - its submission that began to
    /// calculate after it, or a run that did (<see cref="CalculationFreshness.FormulasHoldSince"/>), whichever was first. <c>null</c> - neither.
    /// </summary>
    /// <remarks>
    /// After a registry or a lost job the run counts only if it is recorded of this very sheet: the tables that have not been calculated since are named by
    /// the month itself. ⛔ Not for the copy that is asked about: the run may have left it out and calculated the original.
    /// </remarks>
    /// <param name="sheet">Sheet and month.</param>
    /// <param name="at">When it became new.</param>
    /// <param name="ofSource">It is the number of another formula: the month names nobody who has not seen that, so any run that calculated the sheet counts.</param>
    private DateTime? NewSince((int SheetDefId, int Month) sheet, DateTime at, bool ofSource = false)
    {
        DateTime? submitted = _submitted.TryGetValue(sheet, out var submission) && submission.ReadAt >= at ? submission.SubmittedAt : null;
        var run = !ofSource && sheet.SheetDefId == readerCopy?.SheetDefId
            ? null
            : _known.GetValueOrDefault(sheet.Month)?.FormulasHoldSince(sheet.SheetDefId, at, recorded: !ofSource);
        return run is not null && !(submitted < run) ? run : submitted;
    }

    /// <summary>
    /// For an approved sheet submitted after that moment while a registry was being saved: whether the change is in its numbers is not known. Nobody can
    /// calculate them any more, so its readers are what can be made right: once calculated after the submission they agree with it either way.
    /// </summary>
    private DateTime? MayHoldSince((int SheetDefId, int Month) sheet, DateTime at)
        => _submitted.TryGetValue(sheet, out var submission) && submission.ReadAt == SubmissionReadAt.BeforeAnyChange && submission.SubmittedAt >= at
            ? submission.SubmittedAt
            : null;

    /// <summary>The number of the sheet is calculated with what was new at that moment.</summary>
    private bool HasSeen((int SheetDefId, int Month) sheet, DateTime at) => NewSince(sheet, at) is not null;

    /// <summary>The months other than this one that no recalculation may write; two questions, and only when something is old.</summary>
    private Task<HashSet<int>> FrozenAsync(CancellationToken ct) => FrozenAsync([.. _months.Where(m => m != periodKey)], ct);

    /// <summary>A copy of a sheet asks.</summary>
    internal bool IsOfCopy => readerCopy is not null;

    /// <summary>The state of months, asked for the whole document: what the caller knows, and one command for the rest. Kept for the other sheets.</summary>
    /// <param name="months">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<IReadOnlyDictionary<int, CalculationFreshness>> WholeAsync(IReadOnlyCollection<int> months, CancellationToken ct)
    {
        if (asked is not null)
        {
            _whole.TryAdd(periodKey, asked);
        }

        foreach (var month in months.Where(m => known?.ContainsKey(m) == true))
        {
            _whole.TryAdd(month, known![month]);
        }

        var unknown = months.Where(m => !_whole.ContainsKey(m)).Distinct().ToList();
        if (unknown.Count == 1)
        {
            _whole[unknown[0]] = await Documents.Issues.SheetMonthState
                .FreshnessAsync(methodologies, documentId, unknown[0], tableDefIds: null, ct).ConfigureAwait(false);
        }
        else if (unknown.Count > 1)
        {
            foreach (var (month, state) in await Documents.Issues.SheetMonthState
                         .FreshnessManyAsync(methodologies, documentId, unknown, tableDefIds: null, ct).ConfigureAwait(false))
            {
                _whole[month] = state;
            }
        }

        return months.Distinct().Where(_whole.ContainsKey).ToDictionary(m => m, m => WithWholeApproval(_whole[m]));
    }

    /// <summary>Whether a result named by a month column is kept in that month: a year layout, and not a copy, which keeps all of its numbers itself.</summary>
    internal bool KeepsResultsByMonth => yearLayout && readerCopy is null;

    /// <summary>Those of the months that no recalculation may write.</summary>
    /// <param name="others">Months other than this one.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<HashSet<int>> FrozenAsync(IReadOnlyCollection<int> others, CancellationToken ct)
    {
        if (periods is null || others.Count == 0)
        {
            return [];
        }

        var states = _states ?? await periods.FindPeriodStatesAsync(documentId, others, ct).ConfigureAwait(false);
        var window = await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false);
        return [.. others.Where(m => DocumentStaleMonths.LockedReason(states.GetValueOrDefault(m), archived: false, window, allApproved: false) is not null)];
    }

    /// <summary>An approved sheet keeps its numbers, and one the document does not have holds none.</summary>
    private bool LeftOut(CalculationFreshness? month, int monthKey, int sheetDefId)
        => month is not null
           && (IsApproved(month, monthKey, sheetDefId) || (sheetDefId != readerCopy?.SheetDefId && NotInDocument(sheetDefId)));

    /// <summary>
    /// Whether no recalculation writes the numbers of the sheet in the month. For its own sheet the copy that asks is meant: the original says nothing
    /// about it, and its state comes with its submissions.
    /// </summary>
    private bool IsApproved(CalculationFreshness month, int monthKey, int sheetDefId)
        => sheetDefId == readerCopy?.SheetDefId
            ? _submitted.TryGetValue((sheetDefId, monthKey), out var ofCopy) && ofCopy.Approved
            : month.ApprovedSheets.Contains(sheetDefId);

    /// <summary>
    /// A month that is approved as a whole says so of every sheet of this template version too. A month on another version names its sheets by the ids of
    /// that version, and none of them would be found here, although nothing in the month may be calculated any more.
    /// </summary>
    private CalculationFreshness WithWholeApproval(CalculationFreshness month)
    {
        if (month.IncludedSheets is not { Count: > 0 } included || month.ApprovedSheets.Count == 0)
        {
            return month;
        }

        var approved = month.ApprovedSheets.ToHashSet();
        if (!included.All(approved.Contains))
        {
            return month;
        }

        approved.UnionWith(snapshot.Sheets.Select(s => s.Id));
        return month with { ApprovedSheets = approved };
    }

    /// <summary>
    /// The document does not have the sheet. Asked of this month alone: a document has the same sheets in every month, and a month on another template
    /// version names them by the ids of that version.
    /// </summary>
    private bool NotInDocument(int sheetDefId) => _here?.IncludedSheets?.Contains(sheetDefId) == false;

    /// <summary>
    /// A number an approved first month keeps for the whole year, and a recalculation writes all the same: it is made of months, and one of them is open
    /// for its sheet. The kinds of a version are worked out once and stay beside its dependencies. Not of the copy that asks: it keeps every number in its
    /// own month, and the approval of the original says nothing about it. The same goes for the row of an open month, kept in the first one.
    /// </summary>
    private bool FollowsOpenMonths(Node formula, int month)
        => _yearMonths.Count > 0 && month == _yearMonths[0] && formula.SheetDefId != readerCopy?.SheetDefId
           && _known.GetValueOrDefault(month) is { } first
           && IsApproved(first, month, formula.SheetDefId)
           && !NotInDocument(formula.SheetDefId)
           && _yearMonths.Exists(m => !IsApprovedIn(m, formula.SheetDefId))
           && (IsMadeOfMonths(formula)
               || (_rowMonths.TryGetValue(formula.FormulaId, out var rows) && rows.Exists(m => !IsApprovedIn(m, formula.SheetDefId))));

    /// <summary>This month and those its formulas may read, step by step, whatever sheet they are of.</summary>
    private List<int> MonthsThatMayBeRead()
    {
        if (_yearMonths.Count > 0)
        {
            return MonthsOfYearThatMayBeRead();
        }

        var steps = _reads!.SelectMany(r => r).Distinct().Where(d => d.DependsOnKind != DependencyExtractor.KindCell && Formulas(d).Length > 0)
            .DistinctBy(d => (d.DependsOnKind, d.PeriodOffset)).ToList();
        var months = new List<int> { periodKey };
        for (var i = 0; i < months.Count; i++)
        {
            var read = steps.Select(d => MonthOf(d, months[i])).OfType<int>().Distinct().Except(months).ToList();
            months.AddRange(read);
        }

        months.Sort();
        return months;
    }

    /// <summary>
    /// The same in a year layout, where the column says the month: from every number that the sheets hold in this month, those of the year included, to
    /// the numbers it is made of. A number that none of them is made of can't make one of them old, so its month isn't asked (F186).
    /// </summary>
    private List<int> MonthsOfYearThatMayBeRead()
    {
        var months = new SortedSet<int> { periodKey };
        var next = new Queue<(Node Formula, int Month)>(OwnNumbers(sheetDefId: null));
        var seen = new HashSet<(int FormulaId, int Month)>();
        var followed = new HashSet<(Source Read, int Month)>();
        while (months.Count < _yearMonths.Count && next.TryDequeue(out var node))
        {
            if (!seen.Add((node.Formula.FormulaId, node.Month)))
            {
                continue;
            }

            months.Add(node.Month);
            foreach (var read in _reads![node.Formula.FormulaId].Where(s => followed.Add((s, node.Month))).SelectMany(s => ReadBy(s, node.Month)))
            {
                next.Enqueue(read);
            }
        }

        return [.. months];
    }

    /// <summary>
    /// When the sheets were submitted, one command. The other months of the year are in it only for <see cref="FollowsOpenMonths"/>, which has to know
    /// whether a sheet approved in the first month is open in any of them; how fresh they are nobody asks (F186).
    /// </summary>
    private async Task ReadSubmissionsAsync(CancellationToken ct)
    {
        List<int> others = MayFollowOpenMonths() ? [.. _yearMonths.Except(_months)] : [];
        if (others.Count > 0 && known is not null && others.TrueForAll(known.ContainsKey))
        {
            Know(known);
        }

        if (workflow is null)
        {
            return;
        }

        _submitted = await workflow.GetSubmissionMomentsAsync(documentId, [.. _months, .. others], ct, readerCopy?.SheetCopyId).ConfigureAwait(false);

        // A month on another template version names its sheets by the ids of that version; only its state says whether it is approved as a whole.
        var sheets = snapshot.Sheets.Select(s => s.Id).ToHashSet();
        others = [.. others.Intersect(_submitted.Keys.Where(k => !sheets.Contains(k.SheetDefId)).Select(k => k.Month))];
        if (others.Count > 0)
        {
            Know(await Documents.Issues.SheetMonthState.FreshnessManyAsync(methodologies, documentId, others, tableDefIds: null, ct).ConfigureAwait(false));
        }

        void Know(IReadOnlyDictionary<int, CalculationFreshness> states)
        {
            foreach (var month in others.Where(m => states.GetValueOrDefault(m) is not null))
            {
                _known[month] = WithWholeApproval(states[month]);
            }

            others = [];
        }
    }

    /// <summary>Whether a sheet approved in the first month holds a number of the year that is made of months.</summary>
    private bool MayFollowOpenMonths()
        => _yearMonths.Count > 0
           && _known.GetValueOrDefault(_yearMonths[0]) is { ApprovedSheets.Count: > 0 } first
           && _formulasByTable!.SelectMany(t => t)
               .Any(n => n.SheetDefId != readerCopy?.SheetDefId && first.ApprovedSheets.Contains(n.SheetDefId)
                         && (_rowMonths.ContainsKey(n.FormulaId) || IsMadeOfMonths(n)));

    private bool IsMadeOfMonths(Node formula)
        => (_kinds ??= SharedNumberKinds.Of(snapshot, _dependencies)).Kind(formula.FormulaId) is SharedNumberKind.Total or SharedNumberKind.OfMonths;

    /// <summary>Whether the original of a sheet is approved in a month of the year; of a month that was not asked its submission says so.</summary>
    private bool IsApprovedIn(int month, int sheetDefId)
        => _known.GetValueOrDefault(month) is { } state
            ? IsApproved(state, month, sheetDefId)
            : _submitted.TryGetValue((sheetDefId, month), out var submission) && submission.Approved;

    /// <summary>The month a formula reads when it is calculated for a month; <c>null</c> - outside the year.</summary>
    private static int? MonthOf(Source read, int month)
    {
        var number = read.DependsOnKind switch
        {
            DependencyExtractor.KindCrossPeriod => (month % 100) + (read.PeriodOffset ?? 0),
            DependencyExtractor.KindCrossPeriodAbsolute => read.PeriodOffset ?? 0,
            _ => month % 100,
        };
        return number == month % 100 || number is >= 1 and <= MonthsOfYear ? (month / 100 * 100) + number : null;
    }

    /// <summary>The formulas of the column that is read; looked for once, however many formulas read it.</summary>
    private Node[] Formulas(Source read)
    {
        if (!_formulasOfSource.TryGetValue((read.TableDefId, read.ColumnDefId), out var formulas))
        {
            formulas = [.. _formulasByTable![read.TableDefId].Where(n => Reads(read, n))];
            _formulasOfSource.Add((read.TableDefId, read.ColumnDefId), formulas);
        }

        return formulas;
    }

    private bool Reads(Source read, Node formula)
    {
        Steps++;
        return read.ColumnDefId is not { } column || formula.ColumnDefId is not { } own || column == own;
    }

    /// <summary>How often a formula was looked at for one that reads it: the cost of the question besides the commands, for its ceiling test.</summary>
    internal long Steps { get; private set; }

    /// <summary>A column a formula reads, in which month; the row is left out, since the rows of a table may have a formula each.</summary>
    private readonly record struct Source(byte DependsOnKind, int TableDefId, int? ColumnDefId, short? PeriodOffset);

    /// <param name="FormulaId">Formula.</param>
    /// <param name="TableDefId">Its table.</param>
    /// <param name="ColumnDefId">Its column.</param>
    /// <param name="SheetDefId">Its sheet.</param>
    /// <param name="ReadsSheetName">It may show the name of its sheet: no dependency says so, only its text.</param>
    private sealed record Node(int FormulaId, int TableDefId, int? ColumnDefId, int SheetDefId, bool ReadsSheetName);
}
