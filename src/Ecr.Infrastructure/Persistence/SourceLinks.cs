// src/Ecr.Infrastructure/Persistence/SourceLinks.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P2 (DESIGN §3, AC-3/AC-7): джерело залежних документів — ШАБЛОН-джерело з його налаштуваннями (стан,
/// політика, перерахунок залежних). Споживачі (каскад, ворота, проблеми, нічний детектор…) ключуються
/// ребром (<see cref="EdgeKey"/>).
/// </summary>
/// <param name="SourceTemplateId">Шаблон-джерело — ключ.</param>
/// <param name="TemplateCode">Код шаблону-джерела.</param>
/// <param name="State">Стан-ворота (<c>cfg.Template.SourceState</c>).</param>
/// <param name="Policy">Політика згоди на зміну джерела.</param>
/// <param name="RecalculateDependents">Ставити перерахунок залежних.</param>
/// <param name="UpdatedAt">Остання зміна стану-воріт, UTC; <c>null</c> — не змінювався.</param>
public sealed record SourceLink(
    int SourceTemplateId,
    string TemplateCode,
    DocumentSourceState State,
    DocumentSourcePolicy Policy,
    bool RecalculateDependents,
    DateTime? UpdatedAt = null)
{
    /// <summary>Код для журналу й переліків — код шаблону-джерела.</summary>
    public string Code => TemplateCode;

    /// <summary>Назва джерела в причині задачі.</summary>
    public string Describe => string.Create(CultureInfo.InvariantCulture, $"source template {SourceTemplateId}");

    /// <summary>Ключ ребра графа (<see cref="Ecr.Application.DocumentDependencies.TemplateDependency.EdgeKey"/>).</summary>
    public int EdgeKey => -SourceTemplateId;

    /// <summary>
    /// Префікс ключа записаного стану джерела в прогоні споживача (<c>CalculationRun.SourceStateJson</c>): <c>t{шаблон}</c>
    /// (стани, записані під id зв'язки, переписала міграція P4).
    /// </summary>
    public string StatePrefix => StatePrefixOf(SourceTemplateId);

    /// <summary>
    /// ✎ integ-recalc-source-skew (review L, LOW): the SINGLE rule for the source state prefix - for a link (<see cref="StatePrefix"/>),
    /// and for a graph edge (source template = <c>-EdgeKey</c>, year-press detector).
    /// </summary>
    /// <param name="sourceTemplateId">Source template.</param>
    /// <returns><c>t{template}</c>.</returns>
    public static string StatePrefixOf(int sourceTemplateId)
        => string.Create(CultureInfo.InvariantCulture, $"t{sourceTemplateId}");

    /// <summary>Source state prefix by graph edge key (<see cref="EdgeKey"/> = <c>-template</c>).</summary>
    /// <param name="edgeKey">Edge key.</param>
    /// <returns><c>t{template}</c>.</returns>
    public static string StatePrefixOfEdge(int edgeKey) => StatePrefixOf(-edgeKey);

    /// <summary>Ціль злитої задачі впливу джерела (<see cref="RegistryImpactRecalculationTarget"/>).</summary>
    /// <param name="year">Рік.</param>
    /// <param name="month">Місяць; <c>null</c> — увесь рік.</param>
    /// <param name="includeApproved">Перекриття адміністратора «й затверджені».</param>
    /// <param name="sourceProjectId">Проєкт документа-джерела; <c>null</c> — усі проєкти.</param>
    /// <param name="approvedDropped">The override was asked for and no longer holds.</param>
    public string Target(int year, int? month, bool includeApproved = false, int? sourceProjectId = null, bool approvedDropped = false)
        => RegistryImpactRecalculationTarget.ForDirectSourceChange(
            SourceTemplateId, year, month, sourceProjectId, includeApproved, approvedDropped);

    /// <summary>Завдання задачі впливу джерела.</summary>
    /// <param name="reason">Причина (журнал задач).</param>
    /// <param name="year">Рік.</param>
    /// <param name="month">Місяць; <c>null</c> — увесь рік.</param>
    /// <param name="hop">Ланка ланцюжка джерел.</param>
    /// <param name="sourceProjectId">Проєкт документа-джерела; <c>null</c> — усі проєкти.</param>
    /// <param name="approvedOverride">Перекриття адміністратора «й затверджені».</param>
    /// <param name="approvedDropped">The override was asked for and no longer holds.</param>
    public RegistryImpactRecalculationRequest Request(
        string reason, int year, int? month, int hop = 0, int? sourceProjectId = null, ApprovedRecalculationOverride? approvedOverride = null,
        bool approvedDropped = false)
        => new(
            0,
            [],
            reason,
            year,
            month,
            hop,
            IncludeApproved: approvedOverride is not null,
            OverrideUserId: approvedOverride?.UserId,
            OverrideReason: approvedOverride?.Reason,
            SourceTemplateId: SourceTemplateId,
            SourceProjectId: sourceProjectId,
            ApprovedDropped: approvedDropped,
            OverrideConfirmedAt: approvedOverride?.ConfirmedAt);
}

/// <summary>✎ hse400-direct-ref: читання джерел (<see cref="SourceLink"/>) — одне місце.</summary>
public static class SourceLinks
{
    /// <summary>
    /// ✎ no-hardcode PR4: таблиці, які <c>DOCVALUE</c> взагалі може читати, — з даних шаблону, а не зі списку кодів потоків:
    /// неприбрана таблиця з хоча б однією місячною колонкою (<c>IsMonthColumn</c> + <c>MonthNumber</c>) — читач документа
    /// джерела бере значення лише з них. ✎ fx-source-tables-month-rule (огляд #1233 MED): розкладка сама джерелом не робить —
    /// <see cref="TableLayoutKind.MonthsInColumns"/> = 0 є умовчанням (на live — більшість таблиць).
    /// </summary>
    /// <remarks>
    /// ⚡ fx-source-links-perf-b75: запит іде від місячних колонок (один напівз'єднаний набір), а не «таблиці + корельований
    /// <c>EXISTS</c> по колонках»: у формі <c>IN (SELECT … FROM cfg.TableDef WHERE EXISTS(…cfg.ColumnDef…))</c> план на копії
    /// live (1473 таблиці, 150 тис. колонок) давав ~3,4 млн логічних читань і ~19 с на виклик; тепер ~5,6 тис. і десятки мс.
    /// Сторож — <c>SourceLinksQueryShapeTests</c>.
    /// </remarks>
    /// <param name="db">Контекст.</param>
    /// <returns>Запит Id таблиць (для <c>Contains</c> у запитах викликачів).</returns>
    public static IQueryable<int> ReadableTableIds(EcrDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        return (from c in db.ColumnDefs.AsNoTracking()
                where !c.IsDeleted && c.IsMonthColumn && c.MonthNumber != null
                join d in db.TableDefs.AsNoTracking() on c.TableDefId equals d.Id
                where !d.IsDeleted
                select d.Id)
            .Distinct();
    }

    /// <summary>
    /// The same rule in SQL, for the instance <c>i</c>: its table is readable and belongs to a sheet of the template <c>t.Id</c>.
    /// </summary>
    internal const string ReadableTableSql = """
        EXISTS (SELECT 1
                  FROM cfg.TableDef AS td
                  JOIN cfg.SheetDef AS s ON s.Id = td.SheetDefId AND s.IsDeleted = 0
                  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.TemplateId = t.Id
                 WHERE td.Id = i.TableDefId AND td.IsDeleted = 0
                   AND EXISTS (SELECT 1 FROM cfg.ColumnDef AS c WITH (FORCESEEK (UQ_ColumnDef (TableDefId)))
                                WHERE c.TableDefId = td.Id AND c.IsDeleted = 0 AND c.IsMonthColumn = 1 AND c.MonthNumber IS NOT NULL))
        """;

    /// <summary>
    /// Усі джерела ОДНИМ запитом і без графа: шаблони ребер виду 6 і шаблони, які <c>DOCVALUE</c>
    /// взагалі може читати (один документ на проєкт і таблиця з місячними колонками — <see cref="ReadableTableIds"/>; те саме
    /// правило, що перевірка публікації, AC-20).
    /// </summary>
    /// <remarks>
    /// ⛔ Гарячі шляхи (хук правки, затвердження, проблеми, оцінка впливу) питають джерела раніше за будь-який вихід: граф тут
    /// будувався б для кожного документа, зокрема не-джерела. Споживачів однаково називає граф — шаблон без споживачів нікого
    /// не будить.
    /// </remarks>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="directTemplateIds">Шаблони прямих ребер графа, відомі викликачу; <c>null</c> — лише за правилом вище.</param>
    /// <returns>За шаблоном.</returns>
    public static async Task<List<SourceLink>> LoadAsync(
        EcrDbContext db, CancellationToken ct, IReadOnlyCollection<int>? directTemplateIds = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        var known = directTemplateIds?.ToList() ?? [];

        // Only templates with one document per project are asked for their tables, from the template down by seeks and up to the first
        // table that can be read. Over ReadableTableIds the month columns of every template were read on each submit and approval
        // (23,000 pages in a database with many templates). The rule is the same one; a test compares the two.
        // ⚠ APPLY with TOP (1), not EXISTS: the optimizer turns EXISTS into a join in an order of its own, which changes with the statistics.
        var withMonths = db.Database.SqlQuery<int>($"""
            SELECT t.Id AS Value
              FROM cfg.Template AS t
             CROSS APPLY (SELECT TOP (1) 1 AS Found
                            FROM cfg.TemplateVersion AS v WITH (FORCESEEK)
                            JOIN cfg.SheetDef AS s WITH (FORCESEEK) ON s.TemplateVersionId = v.Id
                            JOIN cfg.TableDef AS d WITH (FORCESEEK) ON d.SheetDefId = s.Id
                            JOIN cfg.ColumnDef AS c WITH (FORCESEEK) ON c.TableDefId = d.Id
                           WHERE v.TemplateId = t.Id AND s.IsDeleted = 0 AND d.IsDeleted = 0
                             AND c.IsDeleted = 0 AND c.IsMonthColumn = 1 AND c.MonthNumber IS NOT NULL) AS readable
             WHERE t.SingleDocumentPerProject = 1
            """);
        var rows = await (
                from t in db.Templates.AsNoTracking()
                where known.Contains(t.Id)
                      || db.FormulaDependencies.Any(d => d.SourceTemplateId == t.Id)
                      || withMonths.Contains(t.Id)
                orderby t.Id
                select new { t.Id, t.Code, t.SourceState, t.SourcePolicy, t.SourceRecalculateDependents, t.SourceStateChangedAt })
            .ToListAsync(ct).ConfigureAwait(false);

        return [.. rows.Select(t => new SourceLink(
            t.Id, t.Code, t.SourceState, t.SourcePolicy, t.SourceRecalculateDependents,
            t.SourceStateChangedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null))];
    }

    /// <summary>Скільки різних наборів «ревізія × відбиток × шаблони ребер» тримати; понад — кеш скидається цілком.</summary>
    internal const int MaxCachedLoads = 64;

    private static readonly Ecr.Application.Common.BoundedCache<(string Scope, string Revision, string Fingerprint, string Known), IReadOnlyList<SourceLink>> CachedLoads
        = new(MaxCachedLoads);

    /// <summary>Скільки разів читання джерел дійшло до бази через <see cref="LoadCachedAsync"/> (для тестів).</summary>
    internal static long CachedLoadMisses => Interlocked.Read(ref _cachedLoadMisses);

    private static long _cachedLoadMisses;

    /// <summary>
    /// ⚡ b32 issues-source-batch: те саме, що <see cref="LoadAsync"/>, але без повторного читання, поки джерела не змінились —
    /// для ЧИТАЛЬНИХ шляхів (панель проблем), які питають їх на кожне відкриття. Ключ: ревізія графа залежностей (публікація,
    /// чернетки, документи — вона ж стереже потоки таблиць шаблону) × відбиток <c>cfg.Template</c> (стан, політика, перерахунок,
    /// момент зміни стану, код) × шаблони ребер, відомі викликачу. Відбиток — один агрегат по ~5 рядках замість запиту з
    /// підзапитами по версіях і таблицях.
    /// </summary>
    /// <remarks>
    /// ⛔ Лише поза транзакцією: усередині неї (запис, що змінює налаштування джерела й одразу читає) кеш не чіпається.
    /// Шляхи запису (<see cref="LoadAsync"/>) кеш не використовують.
    /// </remarks>
    /// <param name="db">Контекст.</param>
    /// <param name="revision">Ревізія графа залежностей документів (<c>DependencyGraphSnapshot.Revision</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="directTemplateIds">Шаблони прямих ребер графа, відомі викликачу; <c>null</c> — лише за правилом <see cref="LoadAsync"/>.</param>
    public static async Task<List<SourceLink>> LoadCachedAsync(
        EcrDbContext db, string revision, CancellationToken ct, IReadOnlyCollection<int>? directTemplateIds = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(revision);
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
        {
            return await LoadAsync(db, ct, directTemplateIds).ConfigureAwait(false);
        }

        var fingerprint = await db.Templates.AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                Changed = g.Max(t => t.SourceStateChangedAt),
                Sum = g.Sum(t => (long)t.Id
                                 * ((((int)t.SourceState + 1) * 7) + (((int)t.SourcePolicy + 1) * 3)
                                    + (t.SourceRecalculateDependents ? 1 : 0) + (t.SingleDocumentPerProject ? 5 : 0)
                                    + t.Code.Length)),
            })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var connection = db.Database.GetDbConnection();
        var key = (
            $"{connection.DataSource}|{connection.Database}",
            revision,
            string.Create(CultureInfo.InvariantCulture, $"{fingerprint?.Count}:{fingerprint?.Changed?.Ticks}:{fingerprint?.Sum}"),
            string.Join(',', (directTemplateIds ?? []).Distinct().Order()));
        if (CachedLoads.TryGetValue(key, out var known))
        {
            return [.. known];
        }

        Interlocked.Increment(ref _cachedLoadMisses);
        var loaded = await LoadAsync(db, ct, directTemplateIds).ConfigureAwait(false);
        CachedLoads.Set(key, loaded);
        return [.. loaded];
    }

    /// <summary>
    /// Таблиці джерела: таблиці шаблону-джерела (усі версії), які <c>DOCVALUE</c> може читати (<see cref="ReadableTableIds"/>;
    /// те саме правило, що в читачі документа й завантажувачі складу).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="sourceTemplateId">Шаблон-джерело.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<List<int>> TableIdsAsync(EcrDbContext db, int sourceTemplateId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return (await TableIdsByTemplateAsync(db, [sourceTemplateId], ct).ConfigureAwait(false))[sourceTemplateId];
    }

    /// <summary>
    /// ✎ integ-recalc-source-skew (review L, MED 1): <see cref="TableIdsAsync"/> for several source templates in one query.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="sourceTemplateIds">Source templates.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Tables by template (a template without tables - an empty list).</returns>
    public static async Task<Dictionary<int, List<int>>> TableIdsByTemplateAsync(
        EcrDbContext db, IReadOnlyCollection<int> sourceTemplateIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(sourceTemplateIds);
        var result = sourceTemplateIds.Distinct().ToDictionary(t => t, _ => new List<int>());
        if (result.Count == 0)
        {
            return result;
        }

        // From the templates down by seeks, as the source reader does. As a join over ReadableTableIds it read the month columns of
        // every template (6,300 pages for a list of a dozen tables). The rule is the same one; a test compares the two.
        var ids = System.Text.Json.JsonSerializer.Serialize(result.Keys);
        var rows = await ReadOnceAsync($"source-tables|{ids}", () => db.Database.SqlQuery<SourceTableRow>($"""
                SELECT v.TemplateId, d.Id
                  FROM OPENJSON({ids}) WITH (Id int '$') AS t
                 INNER LOOP JOIN cfg.TemplateVersion AS v WITH (FORCESEEK) ON v.TemplateId = t.Id
                 INNER LOOP JOIN cfg.SheetDef AS s WITH (FORCESEEK) ON s.TemplateVersionId = v.Id
                 INNER LOOP JOIN cfg.TableDef AS d WITH (FORCESEEK) ON d.SheetDefId = s.Id
                 WHERE s.IsDeleted = 0 AND d.IsDeleted = 0
                   AND EXISTS (SELECT 1 FROM cfg.ColumnDef AS c WITH (FORCESEEK)
                                WHERE c.TableDefId = d.Id AND c.IsDeleted = 0 AND c.IsMonthColumn = 1 AND c.MonthNumber IS NOT NULL)
                """).ToListAsync(ct)).ConfigureAwait(false);
        foreach (var row in rows)
        {
            result[row.TemplateId].Add(row.Id);
        }

        return result;
    }

    /// <summary>Within one read-only request (<see cref="ReadBatchMemo"/>) the value is read once; outside of it - every time.</summary>
    /// <typeparam name="T">Type of the value.</typeparam>
    /// <param name="key">Everything the value depends on.</param>
    /// <param name="read">How to read it.</param>
    internal static Task<T> ReadOnceAsync<T>(string key, Func<Task<T>> read)
        where T : notnull
        => ReadBatchMemo.Current is { } memo ? memo.GetOrAddAsync(key, read) : read();

    /// <summary>A source table and its template.</summary>
    private sealed record SourceTableRow(int TemplateId, int Id);
}
