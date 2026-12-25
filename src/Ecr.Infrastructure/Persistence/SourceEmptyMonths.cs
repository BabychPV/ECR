// src/Ecr.Infrastructure/Persistence/SourceEmptyMonths.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Parsing;
using Ecr.Infrastructure.DocumentDependencies;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// land-gas-silent-zero (R3): місяці документа-споживача, пораховані на місяці потоку HSE400 БЕЗ складу (усі введені
/// значення — нулі), з рядками споживача. Лише читання: результатів, комірок і прогонів не змінює, подання не блокує.
/// </summary>
/// <remarks>
/// <para>
/// Порожній місяць — <see cref="SourceDocumentEmptyMonths"/> із того самого читання, що й склад для Land
/// (<see cref="SourceDocumentCompositionReader"/>, його кеш); стан-ворота й проєкт — джерела (<see cref="SourceLink"/>), тож за
/// <c>ApprovedOnly</c> незатверджений місяць сюди не потрапляє (його називає <c>SourceMonthNotApproved</c>). Від тексту формул
/// (<c>REGFIND</c> довідника складу чи <c>DOCVALUE</c>) ознака не залежить.
/// </para>
/// <para>
/// Рядок зачеплений, коли має актуальний результат версії методології, яка ЧИТАЄ джерело (<c>DOCVALUE</c>): прямо (текст
/// скрипта чи формули) або через колонку-міст своєї таблиці (формула колонки читає джерело, а версія — це поле), і його текст
/// палива чи потоку веде до порожнього потоку (<see cref="SourceMonthEmptyRows"/>).
/// </para>
/// <para>
/// ✎ no-hardcode PR5: «текст → потік» — з AST читачів (<see cref="SourceTableMappings"/>): записи довідника R з
/// <c>REGFIELD(REGFIND('R', …), 'F')</c>, таблиці джерела (текст уже є потоком), пари умов <c>if(x = 'текст', 'таблиця', …)</c>.
/// Неоднозначна умова — вид <see cref="ISourceIssueReader.SourceStreamAmbiguous"/>, а не здогад.
/// </para>
/// <para>
/// ⚠ Немає порожніх місяців (звичайний стан) — лише читання складу з кешу; запити рядків — сталою кількістю на весь виклик,
/// незалежно від кількості періодів.
/// </para>
/// </remarks>
/// <param name="db">Контекст.</param>
/// <param name="graph">Граф залежностей документів.</param>
/// <param name="results">Результати прогонів (розрахункові рядки джерела).</param>
/// <param name="cache">Кеш складу; <c>null</c> — без кешу.</param>
/// <param name="mentions">b25: кеш формул версій, що читають склад; <c>null</c> — без кешу.</param>
/// <param name="monthCodes">Naming of month columns that a template does not link; <c>null</c> — the default.</param>
public sealed class SourceEmptyMonths(
    EcrDbContext db,
    IDependencyGraphProvider graph,
    ICalculationResultStore results,
    SourceDocumentCompositionCache? cache,
    FormulaMentionCache? mentions = null,
    MonthColumnCodes? monthCodes = null)
{
    private static readonly Parser Parser = new();

    /// <summary>Порожні місяці джерела для документа за періоди.</summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKeys">Періоди документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>За періодом і місяцем; лише місяці з хоч одним зачепленим рядком.</returns>
    public async Task<IReadOnlyList<SourceEmptyMonthRow>> ListAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (periodKeys.Count == 0
            || (await graph.GetAsync(ct).ConfigureAwait(false)).TemplateDependencies.Count == 0)
        {
            return [];
        }

        var months = await EmptyMonthsAsync(documentId, periodKeys, ct).ConfigureAwait(false);
        if (months.Count == 0)
        {
            return [];
        }

        var rows = await ConsumerRowsAsync(documentId, [.. months.Select(m => m.PeriodKey).Distinct()], ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var mapping = await MappingAsync(
            [.. rows.SelectMany(r => r.Readers).Distinct()], [.. rows.Select(r => r.TableDefId).Distinct()], ct).ConfigureAwait(false);
        var found = new List<(EmptyMonth Month, List<SourceEmptyMonthConsumerRow> Rows, string Kind)>();
        foreach (var month in months)
        {
            var own = rows.Where(r => r.PeriodKey == month.PeriodKey).ToList();
            SourceMonthConsumerRow Consumer(ConsumerRow r, IReadOnlyCollection<string?> texts) => new(
                r.TableInstanceId, r.RowKey, texts, [.. r.Entered.Where(e => e.Month is null || e.Month == month.Month).Select(e => e.Value)], HasResult: true);

            // Словник довідників з AST, далі — таблиці джерела (текст уже є таблицею), далі — пари умов: перший збіг виграє.
            var identity = month.Streams.Select(s => KeyValuePair.Create(s, s)).ToList();
            var matched = SourceMonthEmptyRows.Match(
                own.Select(r => Consumer(r, r.Texts)), [.. mapping.Registered, .. identity, .. mapping.Pairs], month.Streams);

            // ⛔ Неоднозначне відображення (координатор 15.12): рядок, якого текст не привів до потоку, а читач має неоднозначну
            // умову таблиці, — окрема проблема з усіма порожніми потоками місяця, а не мовчання й не здогад.
            var done = matched.Select(m => (m.TableInstanceId, m.RowKey)).ToHashSet();
            var unsure = SourceMonthEmptyRows.Match(
                own.Where(r => !done.Contains((r.TableInstanceId, r.RowKey)) && mapping.IsAmbiguous(r))
                    .Select(r => Consumer(r, [.. month.Streams])),
                identity,
                month.Streams);

            var byKey = own.ToDictionary(r => (r.TableInstanceId, r.RowKey));
            List<SourceEmptyMonthConsumerRow> Rows(IReadOnlyList<SourceMonthEmptyRow> list) => [.. list.Select(m =>
            {
                var row = byKey[(m.TableInstanceId, m.RowKey)];
                return new SourceEmptyMonthConsumerRow(row.TableDefId, row.TableCode, row.SheetCopyId, row.RowKey, m.Streams);
            })];
            if (matched.Count > 0)
            {
                found.Add((month, Rows(matched), ISourceIssueReader.SourceMonthEmpty));
            }

            if (unsure.Count > 0)
            {
                found.Add((month, Rows(unsure), ISourceIssueReader.SourceStreamAmbiguous));
            }
        }

        return await WithSourceAsync(found, ct).ConfigureAwait(false);
    }

    /// <summary>Місяці періодів, чий потік джерела порожній.</summary>
    private async Task<List<EmptyMonth>> EmptyMonthsAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var bindings = await DocumentSourceMonthGate
            .ConsumerBindingsByPeriodAsync(db, graph, documentId, periodKeys, ct, includeAny: true).ConfigureAwait(false);
        var compositions = new Dictionary<(int SourceTemplateId, int? ProjectId), IReadOnlyList<SourceDocumentEmptyMonth>>();
        var months = new List<EmptyMonth>();

        // perf-issues-year-panel-1s: only the years of the asked periods; the source documents of other years are not read.
        var years = (From: periodKeys.Min() / 100, To: periodKeys.Max() / 100);
        foreach (var (periodKey, links) in bindings.OrderBy(b => b.Key))
        {
            foreach (var binding in links)
            {
                var key = (binding.Id, binding.SourceProjectId);
                if (!compositions.TryGetValue(key, out var empty))
                {
                    compositions[key] = empty = (await new SourceDocumentCompositionReader(db, results, binding.Link.TemplateCode, cache)
                        .ReadCompositionAsync(binding.State == DocumentSourceState.ApprovedOnly, ct, binding.SourceProjectId, years)
                        .ConfigureAwait(false)).EmptyMonths;
                }

                var year = periodKey / 100;
                foreach (var month in DocumentSourceGate.OwnedMonths(binding.PeriodKind, periodKey % 100))
                {
                    var streams = empty.Where(e => e.Year == year && e.Month == month).Select(e => e.Stream).ToList();
                    if (streams.Count > 0)
                    {
                        months.Add(new EmptyMonth(periodKey, year, month, binding, streams));
                    }
                }
            }
        }

        return months;
    }

    /// <summary>
    /// Рядки документа за періоди, чий актуальний результат дала версія, що читає склад: тексти рядка (у річній розкладці —
    /// з усіх екземплярів року: статичні колонки живуть у місяці-якорі) і введені числа власного екземпляра.
    /// </summary>
    private async Task<List<ConsumerRow>> ConsumerRowsAsync(long documentId, List<int> periods, CancellationToken ct)
    {
        var runs = await CurrentRunSelection.RunsOfDocumentAsync(db, documentId, ct).ConfigureAwait(false);
        var runsByPeriod = periods.ToDictionary(
            p => p, p => CurrentRunSelection.Effective(runs, documentId, p).Select(r => r.Id).ToHashSet());
        var runIds = runsByPeriod.Values.SelectMany(r => r).Distinct().ToList();
        var found = (await db.CalculationResults.AsNoTracking()
                .Where(r => r.DocumentId == documentId && periods.Contains(r.PeriodKey) && runIds.Contains(r.CalculationRunId)
                            && r.TableInstanceId != null && r.SourceRowKey != null)
                .Select(r => new { r.PeriodKey, r.CalculationRunId, InstanceId = r.TableInstanceId!.Value, RowKey = r.SourceRowKey!, r.MethodologyVersionId })
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false))
            .Where(r => runsByPeriod[r.PeriodKey].Contains(r.CalculationRunId))
            .ToList();
        var instanceIds = found.Select(r => r.InstanceId).Distinct().ToList();
        var tables = await (
                from i in db.TableInstances.AsNoTracking()
                where i.DocumentId == documentId && periods.Contains(i.PeriodKeyValue) && instanceIds.Contains(i.Id)
                join d in db.TableDefs.AsNoTracking() on i.TableDefId equals d.Id
                join s in db.SheetDefs.AsNoTracking() on d.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                select new { i.Id, i.TableDefId, i.SheetCopyId, d.Code, YearLayout = v.Layout == TemplateLayout.YearWithMonthColumns })
            .ToDictionaryAsync(i => i.Id, ct).ConfigureAwait(false);
        var reads = await ReadersAsync(
                [.. found.Select(r => r.MethodologyVersionId).Distinct()],
                [.. tables.Values.Select(t => t.TableDefId).Distinct()], ct)
            .ConfigureAwait(false);
        var wanted = found
            .Where(r => tables.TryGetValue(r.InstanceId, out var t) && reads.Contains((r.MethodologyVersionId, t.TableDefId)))
            .Select(r => (r.PeriodKey, r.InstanceId, r.RowKey))
            .Distinct()
            .OrderBy(r => r.PeriodKey).ThenBy(r => r.InstanceId).ThenBy(r => r.RowKey, StringComparer.Ordinal)
            .ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        var tableDefIds = wanted.Select(r => tables[r.InstanceId].TableDefId).Distinct().ToList();
        var rowKeys = wanted.Select(r => r.RowKey).Distinct().ToList();
        var firstKey = (periods.Min() / 100) * 100;
        var lastKey = ((periods.Max() / 100) * 100) + 99;
        var cells = await (
                from i in db.TableInstances.AsNoTracking()
                where i.DocumentId == documentId && i.PeriodKeyValue >= firstKey && i.PeriodKeyValue <= lastKey && tableDefIds.Contains(i.TableDefId)
                join r in db.TableRows.AsNoTracking()
                    on new { P = i.PeriodKeyValue, I = i.Id } equals new { P = r.PeriodKeyValue, I = r.TableInstanceId }
                where !r.IsDeleted && rowKeys.Contains(r.RowKeyValue)
                join c in db.CellValues.AsNoTracking()
                    on new { P = r.PeriodKeyValue, R = r.Id } equals new { P = c.PeriodKeyValue, R = c.TableRowId }
                where !c.IsEmpty
                      && (c.ValueString != null || c.ValueRegistryEntryId != null || (c.ValueNumeric != null && !c.IsCalculated))
                join col in db.ColumnDefs.AsNoTracking() on c.ColumnDefId equals col.Id
                select new
                {
                    i.PeriodKeyValue, InstanceId = i.Id, i.TableDefId, i.SheetCopyId, r.RowKeyValue, c.ValueString, c.ValueRegistryEntryId,
                    ColumnCode = col.Code,
                    Entered = c.IsCalculated ? null : c.ValueNumeric, Month = col.IsMonthColumn ? col.MonthNumber : null,
                })
            .ToListAsync(ct).ConfigureAwait(false);
        var names = await NamesAsync([.. cells.Select(c => c.ValueRegistryEntryId).OfType<long>().Distinct()], ct).ConfigureAwait(false);

        // ✎ silent-zero-2 AC-2: текст палива/потоку — лише з колонок, які читає скрипт версії (T9a: Stream/TypeOfStream), а не
        // з будь-якого тексту рядка (примітка «Fuel gas» не робить рядок споживачем порожнього потоку).
        var versionsByRow = found
            .GroupBy(r => (r.PeriodKey, r.InstanceId, r.RowKey))
            .ToDictionary(g => g.Key, g => g.Select(r => r.MethodologyVersionId).Distinct().ToList());
        var restricted = await RestrictedReadColumnsAsync([.. found.Select(r => r.MethodologyVersionId).Distinct()], ct).ConfigureAwait(false);

        var byRow = cells.ToLookup(c => (c.TableDefId, c.SheetCopyId, c.RowKeyValue));
        return
        [
            .. wanted.Select(w =>
            {
                var table = tables[w.InstanceId];
                var own = byRow[(table.TableDefId, table.SheetCopyId, w.RowKey)]
                    .Where(c => c.PeriodKeyValue / 100 == w.PeriodKey / 100)
                    .ToList();
                var textCells = own.Where(c => c.InstanceId == w.InstanceId || table.YearLayout).ToList();
                var readers = versionsByRow[(w.PeriodKey, w.InstanceId, w.RowKey)]
                    .Where(v => reads.Contains((v, table.TableDefId))).ToList();
                if (readers.Count > 0 && readers.TrueForAll(restricted.ContainsKey))
                {
                    var allowed = readers.SelectMany(v => restricted[v]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var narrowed = textCells.Where(c => allowed.Contains(c.ColumnCode)).ToList();
                    if (narrowed.Count > 0)
                    {
                        // Немає тексту в прочитаних колонках — як було (будь-який текст рядка): мовчати гірше, ніж зайве попередження.
                        textCells = narrowed;
                    }
                }

                return new ConsumerRow(
                    w.PeriodKey, w.InstanceId, table.TableDefId, table.Code, table.SheetCopyId, w.RowKey, readers,
                    [
                        .. textCells
                            .SelectMany(c => c.ValueRegistryEntryId is { } entry ? names[entry] : [c.ValueString])
                            .Distinct(),
                    ],
                    [
                        // ✎ silent-zero-2 AC-3: у річній розкладці явний 0 місячної колонки може лежати лише в екземплярі-якорі
                        // (перенесений документ) — число з усіх екземплярів року; місяць відсікає ListAsync (e.Month == місяць).
                        .. own.Where(c => (c.InstanceId == w.InstanceId || table.YearLayout) && c.Entered is not null
                                          && (!table.YearLayout || c.Month is not null))
                            .Select(c => ((int?)c.Month, c.Entered!.Value)),
                    ]);
            }),
        ];
    }

    /// <summary>
    /// Версії-скрипти з ЯВНИМ переліком прочитаних полів (не «усе» і не порожній): код версії → коди колонок. Решта (формули,
    /// «читає будь-що», перелік не записано) — без обмеження.
    /// </summary>
    private async Task<Dictionary<int, HashSet<string>>> RestrictedReadColumnsAsync(List<int> versionIds, CancellationToken ct)
    {
        var rows = await db.MethodologyReadFields.AsNoTracking()
            .Where(f => versionIds.Contains(f.MethodologyVersionId)
                        && db.MethodologyVersions.Any(v => v.Id == f.MethodologyVersionId && v.Engine == MethodologyEngine.Script))
            .Select(f => new { f.MethodologyVersionId, f.FieldCode })
            .ToListAsync(ct).ConfigureAwait(false);
        return rows
            .GroupBy(f => f.MethodologyVersionId)
            .Where(g => !g.Any(f => f.FieldCode == MethodologyReadField.AllFields)
                        && g.Any(f => f.FieldCode != MethodologyReadField.RecordedMarker))
            .ToDictionary(
                g => g.Key,
                g => g.Where(f => f.FieldCode != MethodologyReadField.RecordedMarker).Select(f => f.FieldCode)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Пари (версія методології, таблиця), де версія читає склад — прямо чи через колонку-міст таблиці.</summary>
    private async Task<HashSet<(int VersionId, int TableDefId)>> ReadersAsync(
        List<int> versionIds, List<int> tableDefIds, CancellationToken ct)
    {
        // ⚠ b25: тексти формул опублікованої версії незмінні — з кешу версій (мовний LIKE по формулах таблиць коштував 0,8 с
        // і 8,8 с CPU на панель проблем).
        var docValue = SourceDocumentForms.Name.ToUpperInvariant();
        var versions = await (
                from t in db.TableDefs.AsNoTracking()
                where tableDefIds.Contains(t.Id)
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                select s.TemplateVersionId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var cached = mentions ?? new FormulaMentionCache();
        var tables = tableDefIds.ToHashSet();
        var formulas = (await cached.GetAsync(db, versions, docValue, ct).ConfigureAwait(false)).Values
            .SelectMany(v => v)
            .Where(f => tables.Contains(f.TableDefId))
            .ToList();
        var mentioned = formulas.Select(f => f.ColumnDefId).OfType<int>().Distinct().ToList();
        var columns = db.ColumnDefs.AsNoTracking().Where(c => mentioned.Contains(c.Id));

        // A formula of a row without a column writes into the columns of its row; what a source document gives may be a text too.
        var ofRows = formulas.Where(f => f.ColumnDefId is null).Select(f => f.TableDefId).Distinct().ToList();
        if (ofRows.Count > 0)
        {
            columns = columns.Union(db.ColumnDefs.AsNoTracking().Where(c => ofRows.Contains(c.TableDefId) && !c.IsDeleted
                && c.DataType != CellDataType.Calculated && c.DataType != CellDataType.Lookup && c.DataType != CellDataType.Unit));
        }

        var bridgeColumns = await columns
            .Select(c => new { c.Id, c.TableDefId, c.Code, Month = c.IsMonthColumn ? c.MonthNumber : null })
            .ToListAsync(ct).ConfigureAwait(false);

        // months-by-data: a version reads a month column by its code or by the name whose month it holds, and the links of the template
        // say which name that is (the rule of the calculation, MonthColumnNames).
        var monthTables = bridgeColumns.Where(c => c.Month is not null).Select(c => c.TableDefId).Distinct().ToList();
        var links = monthTables.Count == 0
            ? []
            : await (
                    from link in db.MonthInputAliases.AsNoTracking()
                    join column in db.ColumnDefs.AsNoTracking() on link.ColumnDefId equals column.Id
                    where monthTables.Contains(link.TableDefId) && !column.IsDeleted
                    select new { link.TableDefId, link.Alias, link.MonthNumber, link.ColumnDefId })
                .ToListAsync(ct).ConfigureAwait(false);
        var linksOf = links.ToLookup(l => l.TableDefId, l => new MonthLink(l.Alias, l.MonthNumber, l.ColumnDefId));
        var bridges = bridgeColumns
            .GroupBy(b => b.TableDefId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var names = new MonthColumnNames(linksOf[g.Key], monthCodes ?? MonthColumnCodes.Default);
                    return g.SelectMany(b => names.NamesOf(b.Id, b.Code, b.Month).Append(b.Code)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                });

        var direct = (await db.MethodologyVersions.AsNoTracking()
                .Where(v => versionIds.Contains(v.Id) && v.ScriptText != null
                            && EF.Functions.Collate(EcrDbContext.SqlUpper(v.ScriptText), MethodologyRegistryEdges.BinaryCollation).Contains(docValue))
                .Select(v => v.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        var scripts = (await db.MethodologyVersions.AsNoTracking()
                .Where(v => versionIds.Contains(v.Id) && v.Engine == MethodologyEngine.Script)
                .Select(v => v.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        var fields = (await db.MethodologyReadFields.AsNoTracking()
                .Where(f => versionIds.Contains(f.MethodologyVersionId))
                .Select(f => new { f.MethodologyVersionId, f.FieldCode })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(f => f.MethodologyVersionId, f => f.FieldCode);
        var formulas = (await db.MethodologyFormulas.AsNoTracking()
                .Where(f => versionIds.Contains(f.MethodologyVersionId))
                .Select(f => new { f.MethodologyVersionId, f.Expression, f.ArgumentsCsv })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(f => f.MethodologyVersionId);

        // Версія-скрипт читає скрипт, інша — формули (формули скрипта лишаються в базі, але не рахуються).
        bool Reads(int versionId, HashSet<string> columns)
        {
            if (scripts.Contains(versionId))
            {
                // Перелік полів не записано чи «читає будь-що» — консервативно читач (як інші споживачі D-568).
                var own = fields[versionId].ToList();
                return own.Count == 0 || own.Contains(MethodologyReadField.AllFields) || own.Exists(columns.Contains);
            }

            return formulas[versionId]
                .SelectMany(f => (f.ArgumentsCsv ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Any(a => a.StartsWith('@') && columns.Contains(a[1..]));
        }

        bool ReadsDirectly(int versionId)
            => scripts.Contains(versionId)
                ? direct.Contains(versionId)
                : formulas[versionId].Any(f => SourceDocumentForms.MayUse(f.Expression));

        return
        [
            .. versionIds.SelectMany(v => tableDefIds
                .Where(t => ReadsDirectly(v) || (bridges.TryGetValue(t, out var columns) && Reads(v, columns)))
                .Select(t => (v, t))),
        ];
    }

    /// <summary>
    /// The texts a Lookup cell can be known by: the entry's name as the pages show it (every language), its code, and its text
    /// values - whatever code the registry gives its name field (no fixed field code). So an entry without a value in that field
    /// (made after the field was retired) is still matched by its name or code.
    /// </summary>
    private async Task<ILookup<long, string?>> NamesAsync(List<long> entryIds, CancellationToken ct)
    {
        var entries = entryIds.Count == 0
            ? []
            : await db.RegistryEntries.AsNoTracking()
                .Where(e => entryIds.Contains(e.Id))
                .Select(e => new
                {
                    e.Id,
                    e.Code,
                    e.DisplayL10n,
                    Values = db.RegistryValues.Where(v => v.RegistryEntryId == e.Id && v.ValueString != null)
                        .Select(v => v.ValueString).ToList(),
                })
                .ToListAsync(ct).ConfigureAwait(false);

        return entries
            .SelectMany(
                e => e.DisplayL10n.Values.Values.Append(e.Code).Concat(e.Values),
                (e, text) => (e.Id, Text: (string?)text))
            .ToLookup(x => x.Id, x => x.Text);
    }

    /// <summary>
    /// ✎ no-hardcode PR5: відображення «текст → таблиця джерела» з AST читачів рядків — скриптів і формул версій методологій та
    /// формул шаблону таблиць рядків (<see cref="SourceTableMappings"/>); довідник R — його записи: ключ → поле F.
    /// </summary>
    private async Task<Mapping> MappingAsync(List<int> versionIds, List<int> tableDefIds, CancellationToken ct)
    {
        var docValue = SourceDocumentForms.Name.ToUpperInvariant();
        var byVersion = new Dictionary<int, SourceTableMapping>();
        var scripts = await db.MethodologyVersions.AsNoTracking()
            .Where(v => versionIds.Contains(v.Id) && v.Engine == MethodologyEngine.Script && v.ScriptText != null
                        && EF.Functions.Collate(EcrDbContext.SqlUpper(v.ScriptText), MethodologyRegistryEdges.BinaryCollation).Contains(docValue))
            .Select(v => new { v.Id, v.ScriptText, v.NumericMode, v.Level, v.MethodologyId })
            .ToListAsync(ct).ConfigureAwait(false);
        var methodologyIds = scripts.Select(v => v.MethodologyId).Distinct().ToList();
        var libraries = (await db.Methodologies.AsNoTracking()
                .Where(m => methodologyIds.Contains(m.Id) && m.Kind == MethodologyKind.Library)
                .Select(m => m.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        foreach (var v in scripts)
        {
            byVersion[v.Id] = SourceTableMappings.Of(Ecr.Scripting.ScriptCompiler.Compile(
                    v.ScriptText!,
                    new Ecr.Scripting.ScriptCompileOptions(v.NumericMode, libraries.Contains(v.MethodologyId), IsModuleLevel: v.Level == CalculationLevel.Module))
                .Script?.SourceCalls ?? []);
        }

        var formulas = await db.MethodologyFormulas.AsNoTracking()
            .Where(f => versionIds.Contains(f.MethodologyVersionId) && f.Expression.Contains(SourceDocumentForms.Name)
                        && db.MethodologyVersions.Any(v => v.Id == f.MethodologyVersionId && v.Engine != MethodologyEngine.Script))
            .Select(f => new { f.MethodologyVersionId, f.Expression })
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var group in formulas.GroupBy(f => f.MethodologyVersionId))
        {
            byVersion[group.Key] = SourceTableMappings.Of(
                group.Select(f => Parser.Parse(f.Expression, ExpressionDialect.Methodology).Expression?.Root));
        }

        var templateVersions = await (
                from t in db.TableDefs.AsNoTracking()
                where tableDefIds.Contains(t.Id)
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                select s.TemplateVersionId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var tables = tableDefIds.ToHashSet();
        var byTable = (await (mentions ?? new FormulaMentionCache()).GetAsync(db, templateVersions, docValue, ct).ConfigureAwait(false)).Values
            .SelectMany(v => v)
            .Where(f => tables.Contains(f.TableDefId))
            .GroupBy(f => f.TableDefId)
            .ToDictionary(g => g.Key, g => SourceTableMappings.Of(g.Select(f => Parser.Parse(f.Expression, f.Dialect).Expression?.Root)));

        var all = byVersion.OrderBy(v => v.Key).Select(v => v.Value).Concat(byTable.OrderBy(t => t.Key).Select(t => t.Value)).ToList();
        var registries = all.SelectMany(m => m.Registries)
            .DistinctBy(r => (r.Registry.ToUpperInvariant(), r.Field.ToUpperInvariant()))
            .ToList();
        var codes = registries.Select(r => r.Registry).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var values = codes.Count == 0
            ? []
            : await (
                    from d in db.RegistryDefs.AsNoTracking()
                    where codes.Contains(d.Code)
                    join e in db.RegistryEntries.AsNoTracking() on d.Id equals e.RegistryDefId
                    where !e.IsDeleted && e.IsActive
                    join v in db.RegistryValues.AsNoTracking() on e.Id equals v.RegistryEntryId
                    where v.ValueString != null
                    join f in db.RegistryFieldDefs.AsNoTracking() on v.RegistryFieldDefId equals f.Id
                    select new { Registry = d.Code, EntryId = e.Id, Field = f.Code, f.IsKey, v.ValueString })
                .ToListAsync(ct).ConfigureAwait(false);

        // Текст = значення єдиного ключового поля запису (REGFIND шукає за ключем); складений ключ — неоднозначно.
        var registered = new List<KeyValuePair<string, string>>();
        var unkeyed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var registry in registries)
        {
            var own = values.Where(v => string.Equals(v.Registry, registry.Registry, StringComparison.OrdinalIgnoreCase)).ToList();
            if (own.Where(v => v.IsKey).Select(v => v.Field).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            {
                unkeyed.Add(registry.Registry);
                continue;
            }

            registered.AddRange(
                from entry in own.GroupBy(v => v.EntryId).OrderBy(g => g.Key)
                from key in entry.Where(v => v.IsKey)
                from table in entry.Where(v => string.Equals(v.Field, registry.Field, StringComparison.OrdinalIgnoreCase))
                select KeyValuePair.Create(key.ValueString!, table.ValueString!));
        }

        bool Ambiguous(SourceTableMapping m) => m.Ambiguous || m.Registries.Any(r => unkeyed.Contains(r.Registry));
        return new Mapping(
            registered,
            [.. all.SelectMany(m => m.Pairs)],
            [.. byVersion.Where(v => Ambiguous(v.Value)).Select(v => v.Key)],
            [.. byTable.Where(t => Ambiguous(t.Value)).Select(t => t.Key)]);
    }

    /// <summary>Документ-джерело кожного місяця — той, який обрав завантажувач (найбільший id за рік).</summary>
    private async Task<IReadOnlyList<SourceEmptyMonthRow>> WithSourceAsync(
        List<(EmptyMonth Month, List<SourceEmptyMonthConsumerRow> Rows, string Kind)> found, CancellationToken ct)
    {
        var chosen = new Dictionary<(int SourceTemplateId, int? ProjectId, int Year), long?>();
        var store = new DocumentSourceStore(db, graph);
        foreach (var (month, _, _) in found)
        {
            var key = (month.Binding.Id, month.Binding.SourceProjectId, month.Year);
            if (!chosen.ContainsKey(key))
            {
                var tableIds = await SourceLinks.TableIdsAsync(db, month.Binding.Link.SourceTemplateId, ct).ConfigureAwait(false);
                chosen[key] = (await store.ChosenSourceDocumentAsync(tableIds, month.Year, ct, month.Binding.SourceProjectId).ConfigureAwait(false))?.DocumentId;
            }
        }

        var ids = chosen.Values.OfType<long>().Distinct().ToList();
        var facts = await (
                from d in db.Documents.AsNoTracking()
                where ids.Contains(d.Id)
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new { d.Id, p.Code, d.BusinessKey })
            .ToDictionaryAsync(d => d.Id, ct).ConfigureAwait(false);

        return
        [
            .. found
                .Select(f => (f.Month, f.Rows, f.Kind, Source: chosen[(f.Month.Binding.Id, f.Month.Binding.SourceProjectId, f.Month.Year)]))
                .Where(f => f.Source is { } id && facts.ContainsKey(id))
                .Select(f => new SourceEmptyMonthRow(
                    f.Month.PeriodKey, f.Month.Month, (f.Month.Year * 100) + f.Month.Month, f.Source!.Value,
                    facts[f.Source.Value].Code, facts[f.Source.Value].BusinessKey, f.Rows, f.Kind)),
        ];
    }

    private sealed record EmptyMonth(int PeriodKey, int Year, int Month, ConsumerBinding Binding, IReadOnlyList<string> Streams);

    private sealed record ConsumerRow(
        int PeriodKey, long TableInstanceId, int TableDefId, string TableCode, long? SheetCopyId, string RowKey, IReadOnlyList<int> Readers,
        IReadOnlyList<string?> Texts, IReadOnlyList<(int? Month, decimal Value)> Entered);

    /// <summary>Відображення з AST: записи довідників, пари умов, версії й таблиці з неоднозначною умовою.</summary>
    private sealed record Mapping(
        IReadOnlyList<KeyValuePair<string, string>> Registered,
        IReadOnlyList<KeyValuePair<string, string>> Pairs,
        HashSet<int> AmbiguousVersions,
        HashSet<int> AmbiguousTables)
    {
        public bool IsAmbiguous(ConsumerRow row)
            => AmbiguousTables.Contains(row.TableDefId) || row.Readers.Any(AmbiguousVersions.Contains);
    }

    /// <summary>Завантажувач довідників, якого читання складу не кличе.</summary>
    private sealed class NoRegistries : IRegistrySnapshotLoader
    {
        public static readonly NoRegistries Instance = new();

        public Task<IRegistrySnapshot> LoadAsync(
            IReadOnlyCollection<int> registryDefIds, DateOnly businessDate, DateTime? registryAsOfUtc, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<IRegistrySnapshotSource> LoadSourceAsync(
            IReadOnlyCollection<int> registryDefIds, DateTime? registryAsOfUtc, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
