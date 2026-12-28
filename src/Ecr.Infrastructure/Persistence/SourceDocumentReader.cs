// src/Ecr.Infrastructure/Persistence/SourceDocumentReader.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P1 (людина 30.11, P-1130-HSE400-DIRECT / -PROJ): <see cref="ISourceDocumentValues"/> над
/// документом HSE400 ПРОЄКТУ — ті самі правила складу, що в <see cref="SourceDocumentCompositionReader"/> (власник місяця,
/// F_ з актуальних прогонів, «нульовий місяць → F_ = 0», кеш PERF-11), але без довідника й без підміни.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Проєкт фільтрується ДО вибору документа року (AC-10): документ іншого проєкту (і проєкту золотих тестів
/// <c>HSE400_GOLD</c>) не підставляється ніколи; у проєкті документа немає — <c>null</c>, «немає даних» (AC-4).
/// </para>
/// <para>
/// ✎ hse400-direct-ref P2: стан-ворота — шаблону-джерела (зв'язка B80 до P4, інакше <c>cfg.Template.SourceState</c>); за «Any»
/// (рішення людини 16.11: ApprovedOnly вимкнено) — ПОТОЧНИЙ документ, як живий знімок довідника сьогодні.
/// </para>
/// <para>
/// ✎ AC-20: джерелом бувають лише шаблони «один документ на проєкт» із таблицями-потоками складу HSE400 — відображення,
/// яке P1 уміє читати (<see cref="ListSourceTemplatesAsync"/>).
/// </para>
/// <para>
/// Значення — у канонічних іменах показників складу (назви для розрахунків з даних шаблону, <see cref="SourceExportNames"/>), тобто
/// <c>DOCVALUE('HSE400', 'FG_Internal', 'Density20')</c> бере те саме число, що й
/// <c>REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', рік, місяць, 'FG_Internal', 'Density20'), 'VALUE')</c>.
/// </para>
/// </remarks>
/// <param name="db">Контекст.</param>
/// <param name="results">Результати прогонів (розрахункові рядки <c>F_&lt;X&gt;</c>).</param>
/// <param name="cache">Кеш складу (один на процес); <c>null</c> — без кешу.</param>
/// <param name="logger">Журнал конфліктів власника місяця.</param>
public sealed class SourceDocumentReader(
    EcrDbContext db,
    ICalculationResultStore results,
    SourceDocumentCompositionCache? cache = null,
    ILogger<SourceDocumentCompositionReader>? logger = null) : ISourceDocumentValues
{
    /// <inheritdoc />
    public async Task<int?> ProjectOfDocumentAsync(long documentId, CancellationToken ct)
        => await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<SourceDocumentData?> GetAsync(int projectId, string templateCode, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateCode);

        // Стан-ворота шаблону-джерела (cfg.Template.SourceState); «лише затверджене» — споживач бачить лише затверджені місяці.
        // A setting of the template, as its tables: read once per job (outside a job every time).
        var state = await CalculationJobCache.SharedReadAsync(
            $"source-template-state:{templateCode.ToUpperInvariant()}:g{CalculationJobCache.Current?.ForeignGeneration}",
            () => db.Templates.AsNoTracking()
                .Where(t => t.Code == templateCode)
                .Select(t => (DocumentSourceState?)t.SourceState)
                .FirstOrDefaultAsync(ct),
            ct).ConfigureAwait(false);
        var approvedOnly = state == DocumentSourceState.ApprovedOnly;

        var loader = new SourceDocumentCompositionReader(db, results, templateCode, cache, logger);

        // Only the year asked for: a yearly job asks 12 to 14 times, and the other years, archived ones among them, would be read each time.
        var (rows, years) = await loader.ReadDocumentsAsync(approvedOnly, ct, projectId, (year, year)).ConfigureAwait(false);
        if (!years.Contains(year))
        {
            return null;
        }

        return new SourceDocumentData(
            [.. rows.Where(r => r.Year == year).Select(r => new SourceDocumentValue(r.Month, r.Stream, r.Indicator, r.Value))]);
    }

    /// <inheritdoc />
    public async Task<DateTime?> LastChangedAtAsync(int projectId, string templateCode, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateCode);

        // TOP keeps the order: first which tables are of the template, then their rows. Without it the server asked for the rows of every
        // table of every document without a template and dropped them afterwards.
        const string newest = $"""
            {OwnTables}
            SELECT MAX(own.ModifiedAt) AS DocumentsAt, MAX(newest.At) AS RowsAt
              FROM (SELECT TOP (9223372036854775807) o.PeriodKey, o.Id, o.ModifiedAt FROM own AS o) AS own
             OUTER APPLY (SELECT MAX(r.ModifiedAt) AS At
                            FROM doc.TableRow AS r WHERE r.PeriodKey = own.PeriodKey AND r.TableInstanceId = own.Id) AS newest
            """;
        var live = (await db.Database.SqlQueryRaw<LastChange>(newest, OwnParameters(projectId, templateCode, year))
            .ToListAsync(ct).ConfigureAwait(false))[0];
        DateTime? changed = live.DocumentsAt is not { } document ? null
            : DateTime.SpecifyKind(live.RowsAt is { } row && row > document ? row : document, DateTimeKind.Utc);

        // The year lies in the archive (or a part of it): its rows and documents carry the same times there.
        var archived = await ArchivedAsync(projectId, templateCode, year, ct).ConfigureAwait(false);
        if (archived.Count > 0)
        {
            var archivedRows = await ArchivedSourceDocuments.RowsAsync(db, archived, ct).ConfigureAwait(false);
            var last = DateTime.SpecifyKind(archived.Select(a => a.DocumentModifiedAt).Concat(archivedRows.Select(r => r.ModifiedAt)).Max(), DateTimeKind.Utc);
            changed = changed is null || last > changed ? last : changed;
        }

        return changed;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Ті самі умови, що й вибір документа року в <see cref="SourceDocumentCompositionReader"/> (оригінал, проєкт, рік), але БЕЗ
    /// «найбільшого Id» і без відсіву таблиць-потоків: перевірка доступу бере надмножину, щоб не розійтися з читанням, якщо
    /// правило вибору зміниться.
    /// </remarks>
    public async Task<IReadOnlyList<long>?> SourceDocumentIdsAsync(int projectId, string templateCode, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateCode);

        const string ids = $"{OwnTables} SELECT DISTINCT own.DocumentId AS Value FROM own";
        var live = await db.Database.SqlQueryRaw<long>(ids, OwnParameters(projectId, templateCode, year))
            .ToListAsync(ct).ConfigureAwait(false);
        var archived = await ArchivedAsync(projectId, templateCode, year, ct).ConfigureAwait(false);
        return [.. live.Union(archived.Select(a => a.DocumentId))];
    }

    /// <inheritdoc />
    /// <remarks>
    /// Документ року — той самий вибір, що в читанні (<see cref="SourceDocumentCompositionReader"/>: найбільший Id серед екземплярів
    /// оригіналу проєкту за рік); затверджені місяці — ворота «лише затверджене» (<see cref="DocumentSourceGate.ApprovedMonthTimesAsync"/>:
    /// стани оригіналу аркуша, місяці за періодом-власником). Частина — таблиця-потік шаблону (те, що читає DOCVALUE).
    /// </remarks>
    public async Task<IReadOnlyList<SourceApprovedPart>> ApprovedPartsAsync(int projectId, string templateCode, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateCode);

        // ✎ огляд #1115 LOW: лише таблиці, які DOCVALUE справді читає (SourceLinks.ReadableTableIds, як у SourceDocumentCompositionReader), —
        // затвердження аркуша без них перерахунку не дає. ✎ no-hardcode PR4: правило з даних, а не список кодів потоків.
        var readable = SourceLinks.ReadableTableIds(db);
        var tables = await (
                from t in db.Templates.AsNoTracking()
                where t.Code == templateCode
                join v in db.TemplateVersions.AsNoTracking() on t.Id equals v.TemplateId
                join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
                where !s.IsDeleted
                join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                where readable.Contains(d.Id)
                select d.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        if (tables.Count == 0)
        {
            return [];
        }

        const string last = $"""
            {OwnTables}
            SELECT MAX(own.DocumentId) AS Value
              FROM own WHERE own.TableDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@tables) AS j)
            """;
        var document = (await db.Database.SqlQueryRaw<long?>(
                last,
                [.. OwnParameters(projectId, templateCode, year), new SqlParameter("@tables", JsonSerializer.Serialize(tables))])
            .ToListAsync(ct).ConfigureAwait(false))[0];
        var archived = await ArchivedSourceDocuments.InstancesAsync(db, tables, projectId, (year, year), ct).ConfigureAwait(false);
        document = archived.Select(a => (long?)a.DocumentId).Append(document).Max();
        if (document is not { } documentId)
        {
            return [];
        }

        var approved = await DocumentSourceGate.ApprovedMonthTimesAsync(db, [documentId], tables, ct).ConfigureAwait(false);
        return
        [
            .. approved
                .Where(a => a.Key.Year == year)
                .Select(a => new SourceApprovedPart(a.Key.Month, a.Key.DocumentId, a.Key.TableDefId, a.Value))
                .OrderBy(p => p.Month).ThenBy(p => p.PartId),
        ];
    }

    /// <summary>
    /// The live tables of the template in the year, from the documents of the project and not from the instances of the year (they are those of
    /// every project): those that name the template and those that name none, by one seek of <c>UQ_Document</c>, then a seek per month for each
    /// (<c>UQ_TableInstance</c>). The second branch finds a period key of the year that is not month 1-12, normally none. The same rule as in
    /// <see cref="SourceDocumentCompositionReader"/>: a document gets its template when it is created and keeps it.
    /// </summary>
    /// <remarks>
    /// Not by <c>IX_Document_Template</c>: it has no project, so each document of the template in every other project would be looked up.
    /// Price: a look-up for each document of the project, and 12 seeks for each that names this template or none (YearLookupPagesTests).
    /// </remarks>
    private const string OwnTables = """
        WITH src AS (
            SELECT t.Id AS TemplateId, d.Id, d.ModifiedAt
              FROM cfg.Template AS t
             INNER LOOP JOIN doc.Document AS d WITH (FORCESEEK (UQ_Document (ProjectId))) ON d.ProjectId = @project
             WHERE t.Code = @code AND (d.TemplateId = t.Id OR d.TemplateId IS NULL)),
        found AS (
            SELECT src.TemplateId, src.Id AS DocumentId, src.ModifiedAt, i.PeriodKey, i.Id, i.TableDefId
              FROM src
             CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m (M)
             INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                   ON i.PeriodKey = @year * 100 + m.M AND i.DocumentId = src.Id
             WHERE i.SheetCopyId IS NULL
            UNION ALL
            SELECT src.TemplateId, src.Id, src.ModifiedAt, i.PeriodKey, i.Id, i.TableDefId
              FROM src
             CROSS JOIN (VALUES (0, 0), (13, 99)) AS g (Lo, Hi)
             INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey)))
                   ON i.PeriodKey >= @year * 100 + g.Lo AND i.PeriodKey <= @year * 100 + g.Hi AND i.DocumentId = src.Id
             WHERE i.SheetCopyId IS NULL),
        own AS (
            SELECT found.DocumentId, found.ModifiedAt, found.PeriodKey, found.Id, found.TableDefId
              FROM found
              JOIN cfg.TableDef AS d ON d.Id = found.TableDefId
              JOIN cfg.SheetDef AS s ON s.Id = d.SheetDefId
              JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.TemplateId = found.TemplateId)
        """;

    private static object[] OwnParameters(int projectId, string templateCode, int year)
        => [new SqlParameter("@project", projectId), new SqlParameter("@code", templateCode), new SqlParameter("@year", year)];

    /// <summary>The newest moments of the documents and of the rows; <c>null</c> - there is none.</summary>
    private sealed record LastChange(DateTime? DocumentsAt, DateTime? RowsAt);

    /// <summary>The archived tables of the template's documents of the project in the year.</summary>
    private async Task<List<ArchivedSourceDocuments.Instance>> ArchivedAsync(int projectId, string templateCode, int year, CancellationToken ct)
    {
        var tables = await (
                from t in db.Templates.AsNoTracking()
                where t.Code == templateCode
                join v in db.TemplateVersions.AsNoTracking() on t.Id equals v.TemplateId
                join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
                join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                select d.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        return await ArchivedSourceDocuments.InstancesAsync(db, tables, projectId, (year, year), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceTemplateShape>> ListSourceTemplatesAsync(CancellationToken ct)
    {
        var templates = await db.Templates.AsNoTracking()
            .Where(t => t.SingleDocumentPerProject && t.IsActive)
            .Select(t => new { t.Id, t.Code })
            .ToListAsync(ct).ConfigureAwait(false);
        if (templates.Count == 0)
        {
            return [];
        }

        var templateIds = templates.Select(t => t.Id).ToList();
        var versions = await db.TemplateVersions.AsNoTracking()
            .Where(v => templateIds.Contains(v.TemplateId) && v.Status == TemplateVersionStatus.Published)
            .Select(v => new { v.Id, v.TemplateId, v.PublishedAt })
            .ToListAsync(ct).ConfigureAwait(false);
        var current = versions
            .GroupBy(v => v.TemplateId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).First().Id);
        var versionIds = current.Values.ToList();

        // ✎ no-hardcode PR4: таблиця джерела — та, яку DOCVALUE може читати («місяці в колонках» чи місячні колонки), а не код зі списку потоків.
        // integ-source-doc-reader-generic (Q3): tables without month columns are listed too, so a DOCVALUE on one is rejected with a
        // clear error instead of "no such table" / reading nothing.
        // Two plain queries: the table list, then the readable ids. The readable set stays a filter, never a value computed for
        // every table (SourceLinksQueryShapeTests).
        var ofVersions =
            from s in db.SheetDefs.AsNoTracking()
            where versionIds.Contains(s.TemplateVersionId) && !s.IsDeleted
            join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
            where !d.IsDeleted
            select new { s.TemplateVersionId, d.Id, d.Code };
        var allTables = await ofVersions.ToListAsync(ct).ConfigureAwait(false);
        var readable = SourceLinks.ReadableTableIds(db);
        var readableIds = (await ofVersions.Where(t => readable.Contains(t.Id)).Select(t => t.Id)
            .ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var tables = allTables.Where(t => readableIds.Contains(t.Id)).ToList();
        var tableIds = tables.Select(t => t.Id).ToList();
        var rowKeys = (await db.RowDefs.AsNoTracking()
                .Where(r => tableIds.Contains(r.TableDefId) && !r.IsDeleted)
                .Select(r => new { r.TableDefId, r.RowKeyValue, r.Ordinal, r.ExportName, r.ExportAliasesJson })
                .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(r => r.TableDefId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(r => r.Ordinal)
                    .Select(r => SourceExportNames.Row(r.RowKeyValue, r.ExportName, r.ExportAliasesJson))
                    .ToList());

        // F332: a month column of the type Calculated is a methodology's result, and DOCVALUE takes stored cells.
        var resultColumns = (await db.ColumnDefs.AsNoTracking()
                .Where(c => tableIds.Contains(c.TableDefId) && !c.IsDeleted && c.IsMonthColumn && c.MonthNumber != null
                            && c.DataType == CellDataType.Calculated)
                .OrderBy(c => c.Ordinal)
                .Select(c => new { c.TableDefId, c.Code })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(c => c.TableDefId, c => c.Code);

        var shapes = new List<SourceTemplateShape>();
        foreach (var template in templates.OrderBy(t => t.Code, StringComparer.Ordinal))
        {
            if (!current.TryGetValue(template.Id, out var versionId))
            {
                continue;
            }

            var own = new List<SourceTableShape>();
            foreach (var table in tables.Where(t => t.TemplateVersionId == versionId).OrderBy(t => t.Code, StringComparer.Ordinal))
            {
                own.Add(new SourceTableShape(
                    table.Code, Indicators(rowKeys.GetValueOrDefault(table.Id) ?? []), [.. resultColumns[table.Id]]));
            }

            // ✎ hse400-direct-ref P2 (AC-20): кандидати — усі шаблони «один документ на проєкт», але DOCVALUE читає лише
            // таблиці з місяцями в колонках (✎ no-hardcode PR4, SourceLinks.ReadableTableIds). Шаблон без жодної такої таблиці — не джерело: у вибір
            // редактора й у перевірку він не потрапляє (DOCVALUE на нього — «невідомий шаблон-джерело», а не порожній перелік).
            var withoutMonths = allTables
                .Where(t => t.TemplateVersionId == versionId && !readableIds.Contains(t.Id))
                .Select(t => t.Code)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (own.Count > 0)
            {
                shapes.Add(new SourceTemplateShape(template.Code, own, withoutMonths));
            }
        }

        return shapes;
    }

    /// <summary>
    /// Показники, які дає таблиця: той самий розв'язувач, що в читанні документа (усі рядки «заповнені»), — тож перелік у
    /// редакторі збігається з тим, що <c>DOCVALUE</c> справді знаходить. ✎ no-hardcode-templates PR2: імена — з даних рядків.
    /// </summary>
    private static List<string> Indicators(IReadOnlyList<SourceExportRow> rows)
        => [.. SourceExportNames.Resolve(rows, rows.ToDictionary(r => r.RowKey, _ => 1m, StringComparer.OrdinalIgnoreCase)).Keys];
}
