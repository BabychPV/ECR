// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-common-column-freshness: a value of one month that other months read got a new value, so the results of those months are out of date.
/// </summary>
/// <remarks>
/// <para>
/// In a year layout a common column is kept, and journalled, under the first month of the year. "The results are out of date" compares a
/// month with its OWN journal, so November was submitted with the number of a methodology calculated from the old value whenever no
/// automatic recalculation followed (the setting is off, the document is over the row limit, the job failed).
/// </para>
/// <para>
/// The fact is written once, at the edit, as a mark of <see cref="OutOfDateMarks"/>. The list, the card, "Check" and the submission read
/// the marks already, so none of them has a rule of its own and none of them reads more. Which months read the value is decided by
/// <see cref="MethodologyReaders"/>, the rule of the automatic recalculation.
/// </para>
/// <para>
/// <see cref="AuditWriter"/> calls it in the transaction of the write: a common column written by a person or an import, and what the
/// formulas of the edit write (<see cref="FollowFormulas"/>). A mark that cannot be written takes the value back with it. Month columns that
/// a script reads for another month are looked for by the job of the edit (<c>OnMonthInputsAsync</c>), not in every edit of a month;
/// there a failure fails the job, and its next attempt has the same columns. A job that ends without its result leaves the marks of what it
/// did not work out (<see cref="FailedFormulaJobMarks"/>).
/// </para>
/// </remarks>
public sealed partial class ReaderMonthMarks(
    EcrDbContext db, IClock clock, ITemplateLayoutRegistry? layouts = null, IScriptRuntimeStore? scripts = null,
    // Remembers the columns that no other month reads: an edit of a month then asks nothing. Without it every edit asks.
    IMemoryCache? memory = null, CacheLifetimes? lifetimes = null,
    // The names under which scripts read a column; without it only common columns written by people are marked.
    IMetadataCache? metadata = null,
    // F180: with the setting on, tables with months in columns are kept as in a year layout in every version.
    IMonthColumnRouter? router = null)
{
    /// <param name="Id">Column.</param>
    /// <param name="Code">Its code.</param>
    /// <param name="TableCode">Code of its table.</param>
    /// <param name="IsCommon">It belongs to no month and is kept in the first one.</param>
    /// <param name="OfYearVersion">So says the layout of the version; otherwise the setting, and only in a project that goes by months.</param>
    /// <param name="Frozen">The version is no draft.</param>
    /// <param name="Defaults">Columns of the table with a default: codes, <see cref="ChangedNames.AnyColumn"/> for a month column; <c>null</c> - none.</param>
    private sealed record WrittenColumn(int Id, string Code, string TableCode, bool IsCommon, bool OfYearVersion, bool Frozen, string? Defaults);

    private sealed record ColumnOfVersion(int Id, int TemplateVersionId);

    /// <param name="ProjectId">Project of the document.</param>
    /// <param name="PeriodKey">Month.</param>
    /// <param name="SheetDefId">Sheet.</param>
    /// <param name="IsMarked">It has a mark that says it all; no other is written.</param>
    private sealed record ReaderSheet(int ProjectId, int PeriodKey, int SheetDefId, bool IsMarked);

    private EditPass? _pass;

    /// <summary>The same for cells whose rows are not known: every month that reads the columns is marked.</summary>
    /// <param name="edited">Written cells: document, month they are kept under, column.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task OnInputsWrittenAsync(
        IEnumerable<(long DocumentId, int PeriodKey, int ColumnDefId)> edited, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edited);
        return OnInputsWrittenAsync(edited.Select(e => (e.DocumentId, e.PeriodKey, e.ColumnDefId, UnknownRow)), ct);
    }

    /// <summary>Marks the months that read the common columns just written; call it in the transaction of the edit.</summary>
    /// <param name="edited">Written cells: document, month they are kept under, column, row.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task OnInputsWrittenAsync(
        IEnumerable<(long DocumentId, int PeriodKey, int ColumnDefId, long TableRowId)> edited, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edited);
        if (!SharedMonthColumns.Any(layouts, router))
        {
            return;
        }

        // Asked once for all documents: a batch of an integration writes many of them.
        var written = edited.Distinct().ToList();
        var columns = (await CommonColumnsAsync(written.Select(e => e.ColumnDefId).Distinct(), ct).ConfigureAwait(false)).ToDictionary(c => c.Id);
        var routed = await SharedMonthColumns.RoutedAsync(
            router, [.. written.Where(e => columns.TryGetValue(e.ColumnDefId, out var c) && !c.OfYearVersion).Select(e => e.DocumentId).Distinct()], ct)
            .ConfigureAwait(false);
        var pages = written
            .Where(e => columns.TryGetValue(e.ColumnDefId, out var c) && (c.OfYearVersion || routed.Contains(e.DocumentId)))
            .ToLookup(e => (e.DocumentId, e.PeriodKey), e => (Column: columns[e.ColumnDefId], e.TableRowId));
        if (pages.Count == 0)
        {
            return;
        }

        var readersOf = await ReadersAsync([.. pages.Select(p => (p.Key.DocumentId, p.Key.PeriodKey / 100)).Distinct()], ct).ConfigureAwait(false);
        foreach (var page in pages.Where(p => readersOf[(p.Key.DocumentId, p.Key.PeriodKey / 100)].ByMonths))
        {
            var year = page.Key.PeriodKey / 100;
            var changes = page.GroupBy(c => c.Column.Id, (_, cells) =>
            {
                var ofColumn = cells.ToList();
                var names = new ChangedNames();
                names.Codes.Add(ofColumn[0].Column.Code);

                // A new row has the defaults of the other columns too, and only what was typed into it is written.
                names.AddTable(
                    ofColumn[0].Column.TableCode,
                    [ofColumn[0].Column.Code, .. ofColumn[0].Column.Defaults?.Split('|', StringSplitOptions.RemoveEmptyEntries) ?? []]);
                return new ColumnChange(names, [.. ofColumn.Select(c => (page.Key.PeriodKey, c.TableRowId))]);
            });
            await MarkYearAsync(
                    page.Key.DocumentId, year, readersOf[(page.Key.DocumentId, year)], [.. changes], new HashSet<int> { page.Key.PeriodKey }, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The written common columns that are kept once a year (<see cref="SharedMonthColumns"/>, asked in SQL: here no version is loaded); the others are
    /// remembered and not asked for again.
    /// </summary>
    /// <remarks>
    /// The structure of a published version doesn't change. A draft is remembered no longer than its snapshot
    /// (<see cref="MetadataCache"/>).
    /// </remarks>
    private async Task<List<WrittenColumn>> CommonColumnsAsync(IEnumerable<int> columnIds, CancellationToken ct)
    {
        var everyVersion = router is { AllVersions: true };
        var ask = columnIds.Where(id => memory?.TryGetValue(NotCommonKey(id, everyVersion), out _) != true).ToList();
        if (ask.Count == 0)
        {
            return [];
        }

        var written = await db.Database
            .SqlQuery<WrittenColumn>(
                $"""
                SELECT c.Id AS Id, c.Code AS Code, t.Code AS TableCode,
                       CAST(IIF(c.IsMonthColumn = 0
                                AND ({(byte)TemplateLayout.YearWithMonthColumns} = v.Layout
                                     OR ({everyVersion} = 1 AND {(byte)TableLayoutKind.MonthsInColumns} = t.LayoutKind
                                         AND c.DataType NOT IN ({(byte)CellDataType.Formula}, {(byte)CellDataType.Calculated}))), 1, 0) AS bit) AS IsCommon,
                       CAST(IIF(v.Layout = {(byte)TemplateLayout.YearWithMonthColumns}, 1, 0) AS bit) AS OfYearVersion,
                       CAST(IIF(v.Status = {(byte)TemplateVersionStatus.Draft}, 0, 1) AS bit) AS Frozen,
                       (SELECT N'|' + IIF(d.IsMonthColumn = 1, {ChangedNames.AnyColumn}, d.Code)
                          FROM cfg.ColumnDef AS d
                         WHERE d.TableDefId = c.TableDefId AND d.IsDeleted = 0 AND d.DefaultValue <> N''
                           FOR XML PATH('')) AS Defaults
                  FROM OPENJSON({JsonSerializer.Serialize(ask)}) AS j
                  JOIN cfg.ColumnDef AS c ON c.Id = CAST(j.[value] AS int)
                  JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                  JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var kept = lifetimes ?? CacheLifetimes.Default;
        foreach (var column in written.Where(c => !c.IsCommon))
        {
            var lifetime = column.Frozen ? kept.Metadata : kept.Revision;
            if (lifetime > TimeSpan.Zero)
            {
                memory?.Set(NotCommonKey(column.Id, everyVersion), true, lifetime);
            }
        }

        return written.FindAll(c => c.IsCommon);
    }

    /// <summary>With the setting: it may be switched while the application runs, and then other columns are common.</summary>
    private static string NotCommonKey(int columnId, bool everyVersion)
        => $"reader-months:not-common:{(everyVersion ? "every" : "year")}:{columnId}";

    /// <summary>
    /// From now until the answer is disposed, what formulas write belongs to an edit of <paramref name="editedMonths"/>, and the months that read
    /// it are marked with it. The formulas of a calculation are followed by <see cref="FollowFormulasOfRun"/> and <see cref="OnRunChangedAsync"/>.
    /// </summary>
    /// <param name="editedMonths">Months whose own journal holds the edit.</param>
    /// <param name="templateVersions">Template versions of the document, if they are already read; <c>null</c> - not known.</param>
    public IDisposable FollowFormulas(IEnumerable<int> editedMonths, Func<IReadOnlySet<int>?>? templateVersions = null)
        => Follow(new EditPass([.. editedMonths], templateVersions));

    /// <summary>Marks the months that read what a formula of the edit wrote; call it in the transaction of the write.</summary>
    /// <param name="written">Written cells: document, month they are kept under, column.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task OnFormulasWrittenAsync(
        IEnumerable<(long DocumentId, int PeriodKey, int ColumnDefId)> written, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(written);
        return _pass is { } pass ? MarkReadersAsync(pass, written, inputs: false, ct) : Task.CompletedTask;
    }

    /// <summary>The same with the rows of the cells: a month that does not have them is not marked.</summary>
    /// <param name="written">Written cells: document, month they are kept under, column, row.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task OnFormulasWrittenAsync(
        IEnumerable<(long DocumentId, int PeriodKey, int ColumnDefId, long TableRowId)> written, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(written);
        if (_pass is not { } pass)
        {
            return Task.CompletedTask;
        }

        var rows = written.ToLookup(c => (c.DocumentId, c.PeriodKey, c.ColumnDefId), c => c.TableRowId);
        return MarkReadersAsync(pass, rows.Select(c => c.Key), inputs: false, ct, rows);
    }

    /// <summary>Marks the months whose scripts read, for another month, a month column that was typed or imported.</summary>
    /// <param name="edited">Edited cells: document, month they are kept under, column.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task OnMonthInputsAsync(
        IEnumerable<(long DocumentId, int PeriodKey, int ColumnDefId)> edited, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edited);
        return _pass is { } pass && SharedMonthColumns.Any(layouts, router) ? MarkReadersAsync(pass, edited, inputs: true, ct) : Task.CompletedTask;
    }

    /// <summary>The same with the rows of the cells: a month that does not have them is not marked.</summary>
    /// <param name="edited">Edited cells: document, month they are kept under, column, row.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task OnMonthInputsAsync(
        IEnumerable<(long DocumentId, int PeriodKey, int ColumnDefId, long TableRowId)> edited, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edited);
        if (_pass is not { } pass || !SharedMonthColumns.Any(layouts, router))
        {
            return Task.CompletedTask;
        }

        var rows = edited.ToLookup(c => (c.DocumentId, c.PeriodKey, c.ColumnDefId), c => c.TableRowId);
        return MarkReadersAsync(pass, rows.Select(c => c.Key), inputs: true, ct, rows);
    }

    /// <summary>What the methodologies of the document read: read once per edit.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<MethodologyReaders> ReadersAsync(long documentId, int year, CancellationToken ct)
    {
        if (_pass is not { } pass)
        {
            return await MethodologyReaders.LoadAsync(db, documentId, year, ct).ConfigureAwait(false);
        }

        if (!pass.Readers.TryGetValue((documentId, year), out var readers))
        {
            pass.Readers[(documentId, year)] = readers = await MethodologyReaders.LoadAsync(db, documentId, year, ct).ConfigureAwait(false);
        }

        return readers;
    }

    /// <summary>The same for several documents: the number of commands does not grow with them.</summary>
    private async Task<Dictionary<(long DocumentId, int Year), MethodologyReaders>> ReadersAsync(
        List<(long DocumentId, int Year)> asked, CancellationToken ct)
    {
        if (asked.Count == 1)
        {
            return new() { [asked[0]] = await ReadersAsync(asked[0].DocumentId, asked[0].Year, ct).ConfigureAwait(false) };
        }

        var known = _pass?.Readers ?? [];
        var missing = asked.FindAll(a => !known.ContainsKey(a));
        if (missing.Count > 0)
        {
            foreach (var (key, readers) in await MethodologyReaders.LoadManyAsync(db, missing, ct).ConfigureAwait(false))
            {
                known[key] = readers;
            }
        }

        return known;
    }

    /// <returns>For the numbers of a run: the changed columns that a script reads for another month or by the name of their table.</returns>
    private async Task<HashSet<int>> MarkReadersAsync(
        EditPass pass, IEnumerable<(long DocumentId, int PeriodKey, int ColumnDefId)> cells, bool inputs, CancellationToken ct,
        ILookup<(long DocumentId, int PeriodKey, int ColumnDefId), long>? rowsOf = null)
    {
        var asked = cells.Distinct().ToList();
        var read = new HashSet<int>();
        if (metadata is null || StaysInItsMonths(pass, asked))
        {
            return read;
        }

        foreach (var ofYear in asked.GroupBy(c => (c.DocumentId, Year: c.PeriodKey / 100)).ToList())
        {
            var (documentId, year) = ofYear.Key;
            var readers = await ReadersAsync(documentId, year, ct).ConfigureAwait(false);
            if (readers.IsEmpty)
            {
                continue;
            }

            var versions = await VersionsOfAsync(pass, ofYear.Select(c => c.ColumnDefId), ct).ConfigureAwait(false);
            var routed = (await SharedMonthColumns.RoutedAsync(router, [documentId], ct).ConfigureAwait(false)).Count > 0;
            var elsewhere = new List<ColumnChange>();
            var months = new SortedDictionary<int, ChangedNames>();

            void Add(ChangedNames one, int columnId, int period)
            {
                elsewhere.Add(new ColumnChange(one, [.. rowsOf?[(documentId, period, columnId)].Select(row => (period, row)) ?? []]));
                if (pass.Run is not null && readers.Of(one).Count > 0)
                {
                    read.Add(columnId);
                }
            }

            foreach (var (_, period, columnId) in ofYear)
            {
                if (!versions.TryGetValue(columnId, out var versionId))
                {
                    continue;
                }

                var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
                if (!snapshot.ColumnsById.TryGetValue(columnId, out var column))
                {
                    continue;
                }

                var ofYearVersion = readers.ByMonths && layouts?.IsYearVersion(versionId) == true;
                var one = new ChangedNames { UnknownReadsMonths = pass.Run is not null };
                var shared = SharedMonthColumns.IsShared(router, ofYearVersion, routed, snapshot, column);
                if (shared && !column.IsMonthColumn)
                {
                    if (!inputs)
                    {
                        one.AddCode(snapshot, column); // Written by a person: marked with the edit.
                        Add(one, columnId, period);
                    }

                    continue;
                }

                var names = MonthColumnNames.Of(snapshot, column.TableDefId).NamesOf(column);
                if (shared)
                {
                    one.AddMonth(snapshot, column, byTable: pass.Run is not null);
                    Add(one, columnId, period);
                }

                if (!inputs && !pass.Months.Contains(period))
                {
                    if (!months.TryGetValue(period, out var own))
                    {
                        months[period] = own = new ChangedNames();
                    }

                    own.AddCode(snapshot, column);
                    own.Codes.UnionWith(names);
                }
            }

            await MarkYearAsync(documentId, year, readers, elsewhere, pass.Months, ct).ConfigureAwait(false);
            foreach (var (period, names) in months)
            {
                await MarkAsync(documentId, period, period, readers, names, pass.Months, ct).ConfigureAwait(false);
            }
        }

        return read;
    }

    /// <summary>
    /// Written in the edited months only, and with a page per month: the edited months have it in their own journal, there is nothing to mark
    /// and nothing to ask the database. "The document has no methodology" is not used to save the reads: that answer is remembered for a
    /// minute (<see cref="BoundTablesCache"/>), and nothing repairs the mark missed for a methodology bound meanwhile.
    /// </summary>
    private bool StaysInItsMonths(EditPass pass, List<(long DocumentId, int PeriodKey, int ColumnDefId)> cells)
        => pass.TemplateVersions?.Invoke() is { Count: > 0 } versions
           && router is not { AllVersions: true }
           && !versions.Any(v => layouts?.IsYearVersion(v) == true)
           && cells.TrueForAll(c => pass.Months.Contains(c.PeriodKey));

    private async Task<Dictionary<int, int>> VersionsOfAsync(EditPass pass, IEnumerable<int> columnIds, CancellationToken ct)
    {
        var ask = columnIds.Where(id => !pass.Versions.ContainsKey(id)).Distinct().ToList();
        if (ask.Count > 0)
        {
            var found = await db.Database
                .SqlQuery<ColumnOfVersion>(
                    $"""
                    SELECT c.Id AS Id, s.TemplateVersionId AS TemplateVersionId
                      FROM OPENJSON({JsonSerializer.Serialize(ask)}) AS j
                      JOIN cfg.ColumnDef AS c ON c.Id = CAST(j.[value] AS int)
                      JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                      JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            found.ForEach(c => pass.Versions[c.Id] = c.TemplateVersionId);
        }

        return pass.Versions;
    }

    /// <summary>
    /// Marks the calculated months, except <paramref name="except"/>, on the sheets whose methodologies read the change; not those in
    /// <paramref name="marked"/>, and adds them there. A month that has none of <paramref name="rows"/> reads nothing new (<see cref="MonthsWithoutAsync"/>).
    /// </summary>
    private Task MarkAsync(
        long documentId, int from, int to, MethodologyReaders readers, ChangedNames changed, IReadOnlySet<int> except, CancellationToken ct,
        HashSet<(int, int)>? marked = null, HashSet<(int PeriodKey, long RowId)>? rows = null)
        => MarkMethodologiesAsync(documentId, from, to, readers, readers.Of(changed), except, marked, rows, ct);

    private async Task MarkMethodologiesAsync(
        long documentId, int from, int to, MethodologyReaders readers, HashSet<int> methodologies, IReadOnlySet<int> except,
        HashSet<(int, int)>? marked, HashSet<(int PeriodKey, long RowId)>? rows, CancellationToken ct)
    {
        if (methodologies.Count == 0)
        {
            return;
        }

        // A methodology that reads the RESULTS of one of these is calculated from the old value too, maybe on another sheet.
        if (scripts is not null)
        {
            methodologies = (await scripts.GetReaderClosureAsync([.. methodologies], ct).ConfigureAwait(false)).ToHashSet();
        }

        var found = await ReaderSheetsAsync(documentId, from, to, except, readers.TablesOf(methodologies), ct).ConfigureAwait(false);
        if (_pass?.Run is not null)
        {
            // Also a sheet that is marked already: its pass may be lost, and it reads another number again.
            _markedByRun.UnionWith(found.Select(m => (documentId, m.PeriodKey, m.SheetDefId)));
        }

        var missing = found.FindAll(m => !m.IsMarked && marked?.Contains((m.PeriodKey, m.SheetDefId)) != true);
        if (missing.Count > 0 && rows is { Count: > 0 } && rows.All(r => r.RowId != UnknownRow))
        {
            var without = await MonthsWithoutAsync(documentId, [.. missing.Select(m => m.PeriodKey).Distinct()], rows, ct).ConfigureAwait(false);
            missing.RemoveAll(m => without.Contains(m.PeriodKey));
        }

        marked?.UnionWith(missing.Select(m => (m.PeriodKey, m.SheetDefId)));
        var year = _pass?.Run?.Year;
        foreach (var part in missing.GroupBy(m => year?.Done.Contains(m.PeriodKey) == false).ToList())
        {
            await OutOfDateMarks
                .MarkAsync(
                    db, clock, missing[0].ProjectId,
                    [.. part.Select(m => new OutOfDateMarks.SheetMonth(documentId, m.PeriodKey, m.SheetDefId))],
                    CellChangeOrigins.ReadByOtherMonth, ct, openOnly: _pass?.Run is not null, at: part.Key ? year?.Before : null)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The sheets of the tables in the months that have a current run (a month never calculated has nothing to be out of date) and no such
    /// mark since it: one mark says it all, a hundred edits of a column don't write a hundred. For the numbers of a run also the sheets that have the
    /// mark (<see cref="ReaderSheet.IsMarked"/>): their months get a pass too.
    /// </summary>
    /// <remarks>
    /// ⛔ For an edit a mark counts if it is later than the last start of every run of the document in the YEAR, current or going on. A second mark would
    /// say something new only if a run had started between the two and not read the edit. Such a run is always seen: it writes its row, waits for the lock
    /// that the edit takes here, and then reads (<see cref="JournalOrder"/>). So a calculation that waits in the queue makes nobody mark again: 500 rows
    /// typed in while it waited were 5,500 marks. The year and not the month, for a chain in one process reads the
    /// cells of the year with its first month and gives its start to the later ones, which have no row yet.
    /// <para>
    /// ⛔ While a job of the document RUNS, every edit marks again. In the queue of the database the months of one claim share the cells of the year too, but
    /// each has a start of its own: a month may have taken its start and not stored its row, and what it calculates with was read before the edit. A job
    /// that waits has read nothing, also one that was put back into the queue: what a claim has read ends with it.
    /// </para>
    /// <para>
    /// The recalculation of a whole project may be one piece, without a job for each document. It does not look at the lock and writes its rows late, so
    /// while one that names the project and no document waits or runs, every edit marks again. So it does if the lock was refused.
    /// </para>
    /// <para>
    /// ⛔ The list of jobs may call a job closed that still runs in its process (F372: a server that was silent for a while). No mark is lost, because there all
    /// months of a year share ONE start and a project is not calculated as one piece. A start for each month, or a project as one piece, would lose marks.
    /// </para>
    /// <para>
    /// The numbers of a run (<see cref="OfRun"/>) are written without the lock. There a mark counts only while no other calculation that may write a run of
    /// THIS document waits or runs, in whatever lane: one that names the document, or its project. Every recalculation that calculates names one of them (in
    /// its row, its payload or its target). The run that asks is known and doesn't count as one of them.
    /// </para>
    /// <para>
    /// ⛔ Runs, marks and jobs are asked for in ONE statement: they are seen as of one moment, so a run that ends meanwhile is seen either as going on or as the
    /// current one, never as neither.
    /// </para>
    /// <para>
    /// After a move "from month" the tables are those of two versions, and a month stands on one of them: it is not asked for the sheets of a version it has
    /// no table of. A mark there would name a sheet the month doesn't have, beside the right one or where nothing reads the change. Whether the asked tables are
    /// those of two versions, and the versions of the tables the document has, are read before the statement: a table never changes its version. If they are
    /// of one, no table of a month is read. With tables left behind by a move a version too many may be asked, never one too few.
    /// </para>
    /// </remarks>
    private async Task<List<ReaderSheet>> ReaderSheetsAsync(
        long documentId, int from, int to, IReadOnlySet<int> except, IReadOnlySet<int> tableDefIds, CancellationToken ct)
        => await db.Database
            .SqlQuery<ReaderSheet>(FormattableStringFactory.Create(
                """
                SET NOCOUNT ON;
                /*lock of the journal*/
                DECLARE @asked TABLE (TableDefId int NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, VersionId int NOT NULL);
                INSERT @asked (TableDefId, SheetDefId, VersionId)
                SELECT t.Id, t.SheetDefId, sd.TemplateVersionId
                  FROM (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON({4}) AS j) AS a
                  JOIN cfg.TableDef AS t ON t.Id = a.Id
                  JOIN cfg.SheetDef AS sd ON sd.Id = t.SheetDefId;
                DECLARE @ofTwo bit = (SELECT IIF(MIN(VersionId) < MAX(VersionId), 1, 0) FROM @asked);
                DECLARE @versionOf TABLE (TableDefId int NOT NULL PRIMARY KEY, VersionId int NOT NULL);
                IF @ofTwo = 1
                    INSERT @versionOf (TableDefId, VersionId)
                    SELECT t.Id, sd.TemplateVersionId
                      FROM (SELECT DISTINCT i.TableDefId AS Id
                              FROM doc.Document AS d
                              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey BETWEEN {0} AND {1}
                              JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id
                             WHERE d.Id = {2}) AS a
                      JOIN cfg.TableDef AS t ON t.Id = a.Id
                      JOIN cfg.SheetDef AS sd ON sd.Id = t.SheetDefId;
                WITH Months AS (
                    SELECT d.ProjectId, r.PeriodKey, MAX(r.StartedAt) AS StartedAt
                      FROM doc.Document AS d
                      JOIN calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                        ON r.ProjectId = d.ProjectId AND r.PeriodKey BETWEEN {0} AND {1} AND r.Status = N'Current'
                       AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)
                     WHERE d.Id = {2} AND r.PeriodKey NOT IN (SELECT CAST(e.[value] AS int) FROM OPENJSON({3}) AS e)
                     GROUP BY d.ProjectId, r.PeriodKey)
                SELECT m.ProjectId AS ProjectId, m.PeriodKey AS PeriodKey, s.SheetDefId AS SheetDefId, CAST(s.Marked AS bit) AS IsMarked
                  FROM (SELECT COUNT(*) AS Waiting
                          FROM itg.JobProgress AS w
                         WHERE w.State IN ('Queued', 'Running') AND w.JobCode = {6} AND w.JobId <> {9}
                           AND ({10} = CAST(1 AS bit)
                                OR w.State = 'Running'
                                OR (ISNULL(w.DocumentId, 0) <= 0 AND COALESCE(w.TargetKey, w.JobId) NOT LIKE CONCAT({8}, N'%')
                                    AND ISNULL(TRY_CAST(CASE WHEN ISJSON(w.Payload) = 1 THEN JSON_VALUE(w.Payload, '$.documentId') END AS bigint), 0) <= 0))
                           AND (w.DocumentId = {2}
                                OR (ISNULL(w.DocumentId, 0) <= 0
                                    AND EXISTS (SELECT 1 FROM doc.Document AS own
                                                 WHERE own.Id = {2}
                                                   AND (COALESCE(w.TargetKey, w.JobId) LIKE CONCAT({7}, own.ProjectId, N'-%')
                                                        OR COALESCE(w.TargetKey, w.JobId) LIKE CONCAT({8}, own.Id, N'-%')
                                                        OR TRY_CAST(CASE WHEN ISJSON(w.Payload) = 1 THEN JSON_VALUE(w.Payload, '$.projectId') END AS int)
                                                           = own.ProjectId))))) AS jobs
                 CROSS JOIN (SELECT /*last start*/ AS StartedAt FROM doc.Document AS d WHERE d.Id = {2}) AS began
                 CROSS JOIN Months AS m
                 CROSS APPLY (SELECT MIN(o.VersionId) AS Oldest, MAX(o.VersionId) AS Newest
                                FROM doc.TableInstance AS oi WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                JOIN @versionOf AS o ON o.TableDefId = oi.TableDefId
                               WHERE @ofTwo = 1 AND oi.PeriodKey = m.PeriodKey AND oi.DocumentId = {2}) AS stands
                 CROSS APPLY (SELECT k.SheetDefId, MAX(k.Marked) AS Marked
                                FROM (SELECT asked.SheetDefId, 1 AS Asked, 0 AS Marked
                                        FROM @asked AS asked
                                       WHERE stands.Oldest IS NULL OR asked.VersionId BETWEEN stands.Oldest AND stands.Newest
                                      UNION ALL
                                      SELECT t.SheetDefId, 0, 1
                                        FROM aud.RowChange AS rc
                                        JOIN cfg.TableDef AS t ON t.Id = rc.TableDefId
                                       WHERE jobs.Waiting = 0 AND @joHeld >= 0 AND rc.DocumentId = {2} AND rc.PeriodKey = m.PeriodKey
                                         AND rc.ChangedAt > m.StartedAt AND ({10} = CAST(1 AS bit) OR rc.ChangedAt > began.StartedAt)
                                         AND rc.Origin = {5}) AS k
                               GROUP BY k.SheetDefId
                              HAVING MAX(k.Asked) = 1 AND (MAX(k.Marked) = 0 OR {10} = CAST(1 AS bit))) AS s
                """
                    .Replace("/*lock of the journal*/", _pass?.Run is null ? JournalOrder.EnterToAsk("{2}") : "DECLARE @joHeld int = 0;", StringComparison.Ordinal)
                    .Replace("/*last start*/", _pass?.Run is null ? JournalOrder.LastStart("({0} / 100)", "'20000101'") : "CAST(NULL AS datetime2(3))", StringComparison.Ordinal),
                from, to, documentId, JsonSerializer.Serialize(except), JsonSerializer.Serialize(tableDefIds),
                CellChangeOrigins.ReadByOtherMonth, JobListKinds.RecalculationJobCode,
                ProjectMonthsJobs.ProjectPrefix, DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>("doc"), _pass?.Run?.JobId ?? string.Empty,
                _pass?.Run is not null))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    private sealed class EditPass(HashSet<int> months, Func<IReadOnlySet<int>?>? templateVersions = null, OfRun? run = null)
    {
        /// <summary>Not an edit but the numbers of a run; <c>null</c> - an edit.</summary>
        public OfRun? Run { get; } = run;

        public Func<IReadOnlySet<int>?>? TemplateVersions { get; } = templateVersions;

        /// <summary>Months whose own journal holds the edit.</summary>
        public HashSet<int> Months { get; } = months;

        public Dictionary<(long DocumentId, int Year), MethodologyReaders> Readers { get; init; } = [];

        /// <summary>Template version by column.</summary>
        public Dictionary<int, int> Versions { get; init; } = [];
    }

    private sealed class Following(ReaderMonthMarks owner, EditPass? before) : IDisposable
    {
        public void Dispose() => owner._pass = before;
    }
}
