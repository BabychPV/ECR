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
/// документом HSE400 ПРОЄКТУ — ті самі правила складу, що в <see cref="Hse400CompositionSnapshotLoader"/> (власник місяця,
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
    ILogger<Hse400CompositionSnapshotLoader>? logger = null) : ISourceDocumentValues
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

        // ✎ hse400-direct-ref P2 (DESIGN §3): стан-ворота шаблону-джерела — зв'язки B80, поки вона є (до P4), інакше
        // cfg.Template.SourceState; «лише затверджене» — споживач бачить лише затверджені місяці (як знімок довідника B80).
        var state = await (
                from t in db.Templates.AsNoTracking()
                where t.Code == templateCode
                select new
                {
                    t.SourceState,
                    Binding = db.DocumentSourceBindings.Where(b => b.SourceTemplateId == t.Id).OrderBy(b => b.Id)
                        .Select(b => (DocumentSourceState?)b.SourceState).FirstOrDefault(),
                })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var approvedOnly = (state?.Binding ?? state?.SourceState) == DocumentSourceState.ApprovedOnly;

        var loader = new Hse400CompositionSnapshotLoader(
            NoRegistries.Instance, db, results, enabled: true, Hse400CompositionMapping.RegistryCode, templateCode, cache, logger);
        var (rows, years) = await loader.ReadDocumentsAsync(approvedOnly, ct, projectId).ConfigureAwait(false);
        if (!years.Contains(year))
        {
            return null;
        }

        return new SourceDocumentData(
            [.. rows.Where(r => r.Year == year).Select(r => new SourceDocumentValue(r.Month, r.Stream, r.Indicator, r.Value))]);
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

    /// <summary>Завантажувач довідників, якого читач не кличе ніколи (читання складу його не потребує).</summary>
    private sealed class NoRegistries : IRegistrySnapshotLoader
    {
        public static readonly NoRegistries Instance = new();

        public Task<Ecr.Expressions.Evaluation.IRegistrySnapshot> LoadAsync(
            IReadOnlyCollection<int> registryDefIds, DateOnly businessDate, DateTime? registryAsOfUtc, CancellationToken ct)
            => throw new NotSupportedException("Hse400DocumentReader не читає довідників.");

        public Task<IRegistrySnapshotSource> LoadSourceAsync(
            IReadOnlyCollection<int> registryDefIds, DateTime? registryAsOfUtc, CancellationToken ct)
            => throw new NotSupportedException("Hse400DocumentReader не читає довідників.");
    }
}
