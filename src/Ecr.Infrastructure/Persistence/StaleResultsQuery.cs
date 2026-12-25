using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Документ із застарілими результатами методологій і момент, відколи вони застарілі.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="Since">
/// Найраніша зміна входів після початку актуального прогону (UTC, без <c>Kind</c>: <c>SqlQuery</c> віддає
/// <c>Unspecified</c>, а результат тут лишається <c>IQueryable</c>). L3-01: <c>Kind = Utc</c> ставить споживач,
/// що матеріалізує значення (<c>DocumentStore.StaleResultsBatchAsync</c>); сторож — <c>SqlQueryDateTimeKindTests</c>.
/// </param>
public sealed record StaleDocumentRow(long DocumentId, DateTime? Since);

/// <summary>
/// ЄДИНЕ місце, де живе предикат «результати документа застаріли» для ПЕРЕЛІКУ
/// (перелік, фільтр <c>resultsStale</c> і лічильники <c>/documents/summary</c> компонують САМЕ цей запит).
/// </summary>
/// <remarks>
/// ⚠ Те саме правило, що й <c>MethodologyStore.GetCalculationFreshnessAsync</c> (панель результатів документа),
/// але пакетом: застарілість ВИВОДИТЬСЯ, а не зберігається (міграції немає). Актуальний прогін документа —
/// найновіший <c>Current</c>-прогін періоду, у якому є числа цього документа; вхід змінено, коли в
/// <c>aud.CellChange</c> є правка комірки цього документа за період ПІСЛЯ початку прогону, крім
/// <c>Recalculation</c> (формули шаблону пишуть свої комірки всередині прогону).
///
/// ⛔ N2-03 / stale-for-B (D-324): правка ДОВІДНИКА міряється від <c>COALESCE(InputsAsOfUtc, StartedAt)</c> прогону, а не від
/// його старту: прогін, що переніс (<c>CarryOver</c>) результати з попереднього, лишає ці числа на довіднику старого прогону,
/// і правка між двома прогонами не мусить гаснути. Правки КОМІРОК лишаються від <c>StartedAt</c> навмисно: перенесені
/// аркуші подані й не редагуються, а власні аркуші прогін щойно перерахував — від давнішого моменту вони б лишалися
/// «застарілими» після кожного перерахунку області.
///
/// ⚠ Правка довідника, який читає методологія (RT-25), теж рахується — але НЕ при фільтрі за автором
/// (<c>byUserId</c>): довідник змінила не людина з <c>aud.CellChange</c>.
///
/// ⛔ Видимості тут НЕМАЄ — вона в обробнику: читач, чий доступ звужено нижче проєкту, не отримує
/// значення взагалі (<c>null</c>, поза фільтром і лічильником), бо «застаріло за видимими входами» не
/// доводить, що застарів видимий вихід — це оракул про схований аркуш. Викликач виключає такі проєкти.
///
/// ⛔ LP-45 (P1, перелік 25–60 с → 503): форма запиту — ДВА ПЛОСКІ JOIN + GROUP BY, а не <c>CROSS APPLY</c> із
/// <c>UNION ALL</c> на документ. Корельований варіант оптимізатор виконував вкладеними циклами зі спулом
/// (≈15 млн логічних читань робочої таблиці на 91 документ; 17–18 с на 192 тис. результатів і 4,5 млн правок;
/// 0,6–1,7 с у плоскій формі, ті самі рядки). Семантика не змінена: <c>MIN</c> по тому самому об'єднанні («правки
/// після прогону» + «довідник після входів прогону»). Сторож — <c>DocumentStaleResultsStoreTests</c>.
///
/// ⛔ Довідникова гілка (2026-10-22, rc30): «які довідники читали результати цього прогону» береться ОДНИМ множинним
/// підзапитом <c>used</c> (RegistryUse × CalculationResult періоду, GROUP BY) з <c>INNER HASH JOIN</c>, а не корельованим
/// <c>EXISTS</c> на кожну пару «документ × довідник» і не нерівністю <c>rd.DataChangedAt &gt; …</c> як ведучим з'єднанням. Причина -
/// ЗАНИЖЕНА оцінка: агрегат <c>x</c> (документи періоду) оптимізатор рахує у 2-3 рядки при фактичних сотнях (результати
/// зосереджені в кількох документах), тому ставив <c>used</c> внутрішньою стороною вкладених циклів із <c>Table Spool</c>
/// (виміряно: 77 виконань × 100 тис. рядків = 7,7 млн рядків спулу, 1,2-25 с замість 0,15 с; на Linux CI SQL Server 2019 -
/// 30 с таймаути <c>DocumentStaleResultsStoreTests</c>). Хеш-з'єднання не залежить від оцінки кількості документів.
/// Семантика та сама: <c>MIN</c> по тих самих парах (документ, довідник), дублі прибирає <c>GROUP BY</c> (перевірено
/// збігом кількості рядків і <c>CHECKSUM_AGG</c> з колишньою формою на двох базах). ⚠ <c>INNER HASH JOIN</c> фіксує порядок
/// з'єднань усього запиту - порядок у тексті (x, r, used, rd; першою гілкою x, r, c) зберігати.
///
/// ⚠ Для ВІДОМОГО невеликого набору документів (картка, сторінка при переповненні карти, лікування карти) - НЕ ця форма,
/// звужена зовнішнім <c>IN (…)</c>, а <see cref="StaleResultsByIdsQuery"/> (той самий предикат, вкладені цикли по префіксу
/// <c>IX_CalculationResult_DocRun</c>): ця форма для одного документа читала всю історію його результатів і довідникову
/// частину всього періоду (Land 21.11: 52,8 тис. читань, 4,2 с ЦП; холодна - 6-49 с і 503). Повна карта періоду
/// (<c>StaleResultsMapCache</c>: <c>StaleMap:full</c>, <c>StaleMap:authors</c>) - теж <see cref="StaleResultsByIdsQuery"/>,
/// форма періоду (<see cref="StaleResultsByIdsQuery.PeriodDocuments"/>): ця форма читала історію результатів УСЬОГО періоду
/// тричі (Land: 14-29 тис. читань, у Query Store до 58 с). Тут лишилось те, що компонується в запит переліку підзапитом <c>IN</c>: фільтр
/// <c>resultsStale</c> і лічильники при переповненні карти, річна розкладка.
///
/// ⛔ fx-stale-on-row-delete: "input changed" is <see cref="StaleInputChanges.Journal"/> - cell edits AND row inserts, deletes
/// and restores (<c>aud.RowChange</c>); the period and origin filters live there, the join keeps the document and the run start.
///
/// ⛔ outdated-results-old-statistics: the <c>TOP (2147483647)</c> of <see cref="Documents"/> cuts nothing, it is a barrier for the
/// optimizer. The filter of the list asks for a page of documents that are in this answer. Without the barrier the server moved the
/// document into each part and worked all of them out again for every document the page went through, 80,060 times for a page of 50
/// (1.4 million pages instead of 5,900).
///
/// ⚠ Сирий SQL: <c>aud.*</c> поза моделлю EF. Результат лишається <c>IQueryable</c> — компонується в
/// підзапит <c>IN</c> до <c>Take</c> (фільтр) або звужується до сторінки (позначка).
/// </remarks>
internal static class StaleResultsQuery
{
    /// <summary>Документи періоду із застарілими результатами.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="periodKey">Період (обов'язковий: прогін і правки належать періоду).</param>
    /// <param name="byUserId">Лише правки цього користувача (<c>ChangedByUserId</c>); <c>null</c> — будь-які.</param>
    public static IQueryable<StaleDocumentRow> Documents(EcrDbContext db, int periodKey, int? byUserId = null)
    {
        ArgumentNullException.ThrowIfNull(db);

        var hasBy = byUserId is null ? 0 : 1;
        var by = byUserId ?? 0;

        return db.Database
            .SqlQuery<StaleDocumentRow>(FormattableStringFactory.Create($$"""
                SELECT TOP (2147483647) t.DocumentId AS DocumentId, MIN(t.At) AS Since
                  FROM (
                        SELECT x.DocumentId AS DocumentId, c.ChangedAt AS At
                          FROM (SELECT cr.DocumentId AS DocumentId, MAX(r0.Id) AS RunId
                                  FROM calc.CalculationResult AS cr
                                  JOIN calc.CalculationRun AS r0 ON r0.Id = cr.CalculationRunId
                                 WHERE cr.PeriodKey = {0}
                                   AND r0.PeriodKey = {0}
                                   AND r0.Status = N'Current'
                                 GROUP BY cr.DocumentId) AS x
                          JOIN calc.CalculationRun AS r ON r.Id = x.RunId
                          JOIN {{StaleInputChanges.Journal("{0}")}}
                            ON c.DocumentId = x.DocumentId
                           AND c.ChangedAt > r.StartedAt
                           AND ({1} = 0 OR c.ChangedByUserId = {2})
                        UNION ALL
                        SELECT x.DocumentId AS DocumentId, rd.DataChangedAt AS At
                          FROM (SELECT cr.DocumentId AS DocumentId, MAX(r0.Id) AS RunId
                                  FROM calc.CalculationResult AS cr
                                  JOIN calc.CalculationRun AS r0 ON r0.Id = cr.CalculationRunId
                                 WHERE cr.PeriodKey = {0}
                                   AND r0.PeriodKey = {0}
                                   AND r0.Status = N'Current'
                                 GROUP BY cr.DocumentId) AS x
                          JOIN calc.CalculationRun AS r ON r.Id = x.RunId
                          INNER HASH JOIN (SELECT cr2.CalculationRunId AS RunId, cr2.DocumentId AS DocumentId, u.RegistryDefId AS RegistryDefId
                                             FROM cfg.RegistryUse AS u
                                             JOIN calc.CalculationResult AS cr2 ON cr2.MethodologyVersionId = u.SourceId
                                            WHERE u.SourceKind = 1
                                              AND cr2.PeriodKey = {0}
                                            GROUP BY cr2.CalculationRunId, cr2.DocumentId, u.RegistryDefId) AS used
                            ON used.RunId = x.RunId AND used.DocumentId = x.DocumentId
                          JOIN cfg.RegistryDef AS rd
                            ON rd.Id = used.RegistryDefId
                           AND rd.DataChangedAt > COALESCE(r.InputsAsOfUtc, r.StartedAt)
                         WHERE {1} = 0
                        UNION ALL
                        SELECT f.DocumentId AS DocumentId, f.At AS At
                          FROM ({{StaleFormulaRegistries.BranchOfMonth("{0}")}}) AS f
                         WHERE {1} = 0
                        UNION ALL
                        {{StaleFormulaRegistries.RunlessOfMonth("{0}")}}
                           AND {1} = 0
                       ) AS t
                 GROUP BY t.DocumentId
                """, periodKey, hasBy, by));
    }

    /// <summary>
    /// Карти ВСІХ авторів періоду одним проходом (LP-45, D-432): рівно «перша гілка» <see cref="Documents"/> з
    /// додатковим ключем групування <c>ChangedByUserId</c>. Для автора <c>u</c> рядки з <c>UserId = u</c> дорівнюють
    /// <c>Documents(db, period, u)</c> (ті самі ключі й <c>Since</c>); довідникова гілка сюди НЕ входить (її немає й
    /// у карті автора).
    /// </summary>
    /// <remarks>
    /// ⚠ Карта авторів у кеші (<c>StaleMap:authors</c>) іде формою періоду
    /// <see cref="StaleResultsByIdsQuery.PeriodAuthorDocuments"/>; ця форма лишається ЕТАЛОНОМ періоду (тести рівності порівнюють з нею) - для продуктивного
    /// читання періоду не брати: читає всю історію результатів періоду.
    /// </remarks>
    /// <param name="db">Контекст.</param>
    /// <param name="periodKey">Період.</param>
    public static IQueryable<StaleAuthorRow> AuthorDocuments(EcrDbContext db, int periodKey)
    {
        ArgumentNullException.ThrowIfNull(db);

        return db.Database
            .SqlQuery<StaleAuthorRow>(FormattableStringFactory.Create($$"""
                SELECT c.ChangedByUserId AS UserId, x.DocumentId AS DocumentId, MIN(c.ChangedAt) AS Since
                  FROM (SELECT cr.DocumentId AS DocumentId, MAX(r0.Id) AS RunId
                          FROM calc.CalculationResult AS cr
                          JOIN calc.CalculationRun AS r0 ON r0.Id = cr.CalculationRunId
                         WHERE cr.PeriodKey = {0}
                           AND r0.PeriodKey = {0}
                           AND r0.Status = N'Current'
                         GROUP BY cr.DocumentId) AS x
                  JOIN calc.CalculationRun AS r ON r.Id = x.RunId
                  JOIN {{StaleInputChanges.Journal("{0}")}}
                    ON c.DocumentId = x.DocumentId
                   AND c.ChangedAt > r.StartedAt
                 GROUP BY c.ChangedByUserId, x.DocumentId
                """, periodKey));
    }
}

/// <summary>Документ, застарілий за правками автора, і момент найранішої з них.</summary>
/// <param name="UserId">Автор правки.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="Since">Найраніша правка автора після початку актуального прогону (UTC, без <c>Kind</c> - як <see cref="StaleDocumentRow"/>).</param>
public sealed record StaleAuthorRow(int UserId, long DocumentId, DateTime? Since);
