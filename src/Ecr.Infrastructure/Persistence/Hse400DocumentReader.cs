// src/Ecr.Infrastructure/Persistence/Hse400DocumentReader.cs
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P1 (людина 30.11, P-1130-HSE400-DIRECT / -PROJ): <see cref="ISourceDocumentValues"/> над
/// документом HSE400 ПРОЄКТУ — ті самі правила складу, що в <see cref="Hse400CompositionReader"/> (власник місяця,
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
/// Значення — у канонічних іменах показників складу (<see cref="Hse400CompositionMapping.ToCompositionRows"/>), тобто
/// <c>DOCVALUE('HSE400', 'FG_Internal', 'Density20')</c> бере те саме число, що й
/// <c>REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', рік, місяць, 'FG_Internal', 'Density20'), 'VALUE')</c>.
/// </para>
/// </remarks>
/// <param name="db">Контекст.</param>
/// <param name="results">Результати прогонів (розрахункові рядки <c>F_&lt;X&gt;</c>).</param>
/// <param name="cache">Кеш складу (один на процес); <c>null</c> — без кешу.</param>
/// <param name="logger">Журнал конфліктів власника місяця.</param>
public sealed class Hse400DocumentReader(
    EcrDbContext db,
    ICalculationResultStore results,
    Hse400CompositionCache? cache = null,
    ILogger<Hse400CompositionReader>? logger = null) : ISourceDocumentValues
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
        var state = await db.Templates.AsNoTracking()
            .Where(t => t.Code == templateCode)
            .Select(t => (DocumentSourceState?)t.SourceState)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var approvedOnly = state == DocumentSourceState.ApprovedOnly;

        var loader = new Hse400CompositionReader(db, results, templateCode, cache, logger);
        var (rows, years) = await loader.ReadDocumentsAsync(approvedOnly, ct, projectId).ConfigureAwait(false);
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

        var instances =
            from t in db.Templates.AsNoTracking()
            where t.Code == templateCode
            join v in db.TemplateVersions.AsNoTracking() on t.Id equals v.TemplateId
            join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
            join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
            join i in db.TableInstances.AsNoTracking() on d.Id equals i.TableDefId
            where i.SheetCopyId == null && i.PeriodKeyValue >= year * 100 && i.PeriodKeyValue < (year + 1) * 100
            join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
            where doc.ProjectId == projectId
            select new { i.Id, doc.ModifiedAt };

        var rows = await (
                from i in instances
                join r in db.TableRows.AsNoTracking() on i.Id equals r.TableInstanceId
                select (DateTime?)r.ModifiedAt)
            .MaxAsync(ct).ConfigureAwait(false);
        var document = await instances.Select(i => (DateTime?)i.ModifiedAt).MaxAsync(ct).ConfigureAwait(false);
        return rows is null ? document : document is null ? rows : (rows > document ? rows : document);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Ті самі умови, що й вибір документа року в <see cref="Hse400CompositionReader"/> (оригінал, проєкт, рік), але БЕЗ
    /// «найбільшого Id» і без відсіву таблиць-потоків: перевірка доступу бере надмножину, щоб не розійтися з читанням, якщо
    /// правило вибору зміниться.
    /// </remarks>
    public async Task<IReadOnlyList<long>?> SourceDocumentIdsAsync(int projectId, string templateCode, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateCode);

        return await (
                from t in db.Templates.AsNoTracking()
                where t.Code == templateCode
                join v in db.TemplateVersions.AsNoTracking() on t.Id equals v.TemplateId
                join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
                join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                join i in db.TableInstances.AsNoTracking() on d.Id equals i.TableDefId
                where i.SheetCopyId == null && i.PeriodKeyValue >= year * 100 && i.PeriodKeyValue < (year + 1) * 100
                join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                where doc.ProjectId == projectId
                select doc.Id)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Документ року — той самий вибір, що в читанні (<see cref="Hse400CompositionReader"/>: найбільший Id серед екземплярів
    /// оригіналу проєкту за рік); затверджені місяці — ворота «лише затверджене» (<see cref="DocumentSourceGate.ApprovedMonthTimesAsync"/>:
    /// стани оригіналу аркуша, місяці за періодом-власником). Частина — таблиця-потік шаблону (те, що читає DOCVALUE).
    /// </remarks>
    public async Task<IReadOnlyList<SourceApprovedPart>> ApprovedPartsAsync(int projectId, string templateCode, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateCode);

        // ✎ огляд #1115 LOW: лише таблиці, які DOCVALUE справді читає (таблиці-потоки, як у Hse400CompositionReader), — затвердження
        // аркуша без потоків перерахунку не дає.
        var streams = Hse400CompositionMapping.Streams.ToList();
        var tables = await (
                from t in db.Templates.AsNoTracking()
                where t.Code == templateCode
                join v in db.TemplateVersions.AsNoTracking() on t.Id equals v.TemplateId
                join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
                where !s.IsDeleted
                join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                where !d.IsDeleted && streams.Contains(d.Code)
                select d.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        if (tables.Count == 0)
        {
            return [];
        }

        var document = await (
                from i in db.TableInstances.AsNoTracking()
                where tables.Contains(i.TableDefId) && i.SheetCopyId == null
                      && i.PeriodKeyValue >= year * 100 && i.PeriodKeyValue < (year + 1) * 100
                join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                where doc.ProjectId == projectId
                select (long?)i.DocumentId)
            .MaxAsync(ct).ConfigureAwait(false);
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

        var tables = await (
                from s in db.SheetDefs.AsNoTracking()
                where versionIds.Contains(s.TemplateVersionId) && !s.IsDeleted
                join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                where !d.IsDeleted
                select new { s.TemplateVersionId, d.Id, d.Code })
            .ToListAsync(ct).ConfigureAwait(false);
        var tableIds = tables.Select(t => t.Id).ToList();
        var rowKeys = (await db.RowDefs.AsNoTracking()
                .Where(r => tableIds.Contains(r.TableDefId) && !r.IsDeleted)
                .Select(r => new { r.TableDefId, r.RowKeyValue, r.Ordinal })
                .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(r => r.TableDefId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToList());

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
                var stream = Hse400CompositionMapping.Streams.FirstOrDefault(
                    s => string.Equals(s, table.Code, StringComparison.OrdinalIgnoreCase));
                if (stream is null)
                {
                    continue;
                }

                own.Add(new SourceTableShape(stream, Indicators(stream, rowKeys.GetValueOrDefault(table.Id) ?? [])));
            }

            // ✎ hse400-direct-ref P2 (AC-20): кандидати — усі шаблони «один документ на проєкт», але DOCVALUE читає лише
            // відображення складу HSE400 (таблиці-потоки). Шаблон без жодного потоку (HSE401 тощо) — не джерело: у вибір
            // редактора й у перевірку він не потрапляє (DOCVALUE на нього — «невідомий шаблон-джерело», а не порожній перелік).
            if (own.Count > 0)
            {
                shapes.Add(new SourceTemplateShape(template.Code, own));
            }
        }

        return shapes;
    }

    /// <summary>
    /// Показники, які дає таблиця: те саме відображення, що в читанні документа (усі рядки «заповнені» одиницею), — тож
    /// перелік у редакторі збігається з тим, що <c>DOCVALUE</c> справді знаходить.
    /// </summary>
    private static List<string> Indicators(string stream, IReadOnlyList<string> keys)
        => [.. Hse400CompositionMapping
            .ToCompositionRows(
                keys.Select(k => new Hse400DocumentCell(2000, 1, stream, k, 1m)),
                new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
                {
                    [stream] = Hse400CompositionMapping.RawIndicators(stream, keys),
                })
            .Select(r => r.Indicator)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
}
