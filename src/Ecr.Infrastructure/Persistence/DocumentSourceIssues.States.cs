// src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.States.cs
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>P-1123-20: відбиток стану джерела і його кеш (перенесено без змін з <c>DocumentSourceIssues.cs</c>).</summary>
internal sealed partial class DocumentSourceIssues
{    /// <summary>
    /// ✎ P-1123-20: відбиток кожного періоду <paramref name="periodKeys"/> документа-джерела — одним запитом: рядки
    /// оригіналів таблиць зв'язки (кількість і сума <c>RowVersion</c> невидалених: видалення рядка, вставка, будь-який
    /// запис) і хеш розрахункових <c>F_&lt;X&gt;</c> (екземпляр, рядок, код, значення) актуальних прогонів документа за
    /// період (правило <see cref="CurrentRunSelection"/>: власний документний, інакше прогін усього проєкту). Порожній
    /// перерахунок з тими самими числами хеша не міняє.
    /// </summary>
    private async Task<Dictionary<int, string>> SourceStatesAsync(SourceYear source, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        // ⚡ b32 docopen-followup: submission-target читає це на КОЖЕН аркуш (×20 на відкритті річного документа), а відбиток
        // рахується ≈ 85 мс. Відбиток джерела — один на документ × періоди × таблиці, поки не змінився його ТОКЕН (нижче): тому
        // читач без транзакції бере готовий, а чужий запис (рядки, результати, прогони) токен змінює й відбиток рахується знову.
        var cacheKey = (source.DocumentId, string.Join(',', periodKeys), string.Join(',', source.TableIds));
        string? token = null;
        if (db.Database.CurrentTransaction is null)
        {
            // ✎ perf-live-doc96: у пакеті цілей подання (20 аркушів річного документа) токен — один на пакет, а не на аркуш
            // (≈ 22 мс × 20); поза пакетом — як і раніше, на кожен виклик.
            var memo = Ecr.Application.Ports.ReadBatchMemo.Current;
            token = memo is null
                ? await StateTokenAsync(source, periodKeys, ct).ConfigureAwait(false)
                : await memo.GetOrAddAsync(
                        $"source-state-token|{cacheKey.DocumentId}|{cacheKey.Item2}|{cacheKey.Item3}",
                        () => StateTokenAsync(source, periodKeys, ct))
                    .ConfigureAwait(false);
            if (StateCache.TryGetValue(cacheKey, out var hit) && string.Equals(hit.Token, token, StringComparison.Ordinal))
            {
                return hit.States;
            }
        }

        Interlocked.Increment(ref stateComputations);

        // ⚠ SQL Server 2016 (SqlServer2016FloorTests): без STRING_AGG — рядки F_ повертаються тим самим запитом, хеш — тут.
        var rows = await db.Database
            .SqlQueryRaw<SourceStateRow>(
                """
                SELECT p.Period AS Period, N'R' AS Kind, CONCAT(rs.Cnt, ':', rs.Sm) AS Value, CAST(0 AS bigint) AS Instance
                  FROM (SELECT CAST(j.[value] AS int) AS Period FROM OPENJSON(@periods) AS j) AS p
                 OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                                FROM doc.TableRow AS r
                               WHERE r.IsDeleted = 0 AND r.PeriodKey = p.Period
                                 AND r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i
                                                            WHERE i.DocumentId = @doc AND i.SheetCopyId IS NULL
                                                              AND i.TableDefId IN (SELECT CAST(t.[value] AS int) FROM OPENJSON(@tables) AS t))) AS rs
                UNION ALL
                SELECT res.PeriodKey, N'F',
                       CONCAT(res.TableInstanceId, N'|', res.SourceRowKey, N'|', res.OutputCode, N'|', CONVERT(nvarchar(80), res.[Value])),
                       res.TableInstanceId
                  FROM calc.CalculationRun AS cr
                  JOIN calc.CalculationResult AS res ON res.CalculationRunId = cr.Id
                 WHERE cr.Status = N'Current'
                   AND res.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)
                   AND (cr.DocumentId = @doc
                        OR (cr.DocumentId IS NULL
                            AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @doc)
                            AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own
                                             WHERE own.Status = N'Current' AND own.DocumentId = @doc AND own.PeriodKey = res.PeriodKey)))
                   AND res.DocumentId = @doc AND res.SourceRowKey LIKE N'F[_]%'
                """,
                new Microsoft.Data.SqlClient.SqlParameter("@doc", source.DocumentId),
                new Microsoft.Data.SqlClient.SqlParameter("@periods", System.Text.Json.JsonSerializer.Serialize(periodKeys)),
                new Microsoft.Data.SqlClient.SqlParameter("@tables", System.Text.Json.JsonSerializer.Serialize(source.TableIds)))
            .ToListAsync(ct).ConfigureAwait(false);

        // ⚡ b32 docopen-followup: екземпляри оригіналу таблиць зв'язки — окремим дрібним запитом, а відбір рядків `F_` — тут:
        // підзапит `TableInstanceId IN (…)` усередині запиту результатів планувався вкладеними циклами (≈ 25 тис. пошуків
        // на 3,6 тис. рядків, ≈ 350 мс на кожен виклик submission-target). Склад відбитка той самий.
        var instances = (await db.TableInstances.AsNoTracking()
                .Where(i => i.DocumentId == source.DocumentId && i.SheetCopyId == null && source.TableIds.Contains(i.TableDefId))
                .Select(i => i.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();

        var result = new Dictionary<int, string>();
        foreach (var period in rows.Where(r => r.Kind == "R"))
        {
            var results = rows.Where(r => r.Kind == "F" && r.Period == period.Period && instances.Contains(r.Instance)).Select(r => r.Value).Order(StringComparer.Ordinal);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(string.Join('\n', results))));
            result[period.Period] = period.Value + "|" + hash;
        }

        if (token is not null)
        {
            if (StateCache.Count >= StateCacheLimit)
            {
                StateCache.Clear();
            }

            StateCache[cacheKey] = (token, result);
        }

        return result;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(long DocumentId, string Periods, string Tables), (string Token, Dictionary<int, string> States)> StateCache = new();
    private const int StateCacheLimit = 256;
    private static long stateComputations;

    /// <summary>Скільки разів відбиток стану джерела справді рахувався (не взято з кешу) — лічильник для тестів.</summary>
    internal static long StateComputations => Interlocked.Read(ref stateComputations);

    /// <summary>Скидає кеш відбитків стану джерела (тести).</summary>
    internal static void ClearStateCache() => StateCache.Clear();

    /// <summary>
    /// ⚡ b32 docopen-followup: токен чинності відбитка стану джерела — усе, від чого той залежить, у дешевому вигляді:
    /// штамп рядків оригіналів таблиць за період (<c>R</c>; той самий, що в відбитку), кількість і найбільший Id розрахункових
    /// результатів документа за період (<c>C</c>; результат лише додається й видаляється, значення не правиться) і чинні
    /// прогони документа чи проєкту за період (<c>U</c>; новий чинний прогін — інші Id). Токен читається ДО відбитка: запис між
    /// ними лише зробить токен застарілим і наступне читання порахує знову.
    /// </summary>
    private async Task<string> StateTokenAsync(SourceYear source, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<TokenRow>(
                """
                SELECT CONCAT(N'R', p.Period, N'=', rs.Cnt, N':', rs.Sm) AS Value
                  FROM (SELECT CAST(j.[value] AS int) AS Period FROM OPENJSON(@periods) AS j) AS p
                 OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                                FROM doc.TableRow AS r
                               WHERE r.IsDeleted = 0 AND r.PeriodKey = p.Period
                                 AND r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i
                                                            WHERE i.DocumentId = @doc AND i.SheetCopyId IS NULL
                                                              AND i.TableDefId IN (SELECT CAST(t.[value] AS int) FROM OPENJSON(@tables) AS t))) AS rs
                UNION ALL
                SELECT CONCAT(N'C', res.PeriodKey, N'=', COUNT_BIG(*), N':', MAX(res.Id))
                  FROM calc.CalculationResult AS res
                 WHERE res.DocumentId = @doc AND res.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)
                 GROUP BY res.PeriodKey
                UNION ALL
                SELECT CONCAT(N'U', cr.PeriodKey, N'=', cr.Id)
                  FROM calc.CalculationRun AS cr
                 WHERE cr.Status = N'Current'
                   AND cr.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)
                   AND (cr.DocumentId = @doc
                        OR (cr.DocumentId IS NULL AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @doc)))
                """,
                new Microsoft.Data.SqlClient.SqlParameter("@doc", source.DocumentId),
                new Microsoft.Data.SqlClient.SqlParameter("@periods", System.Text.Json.JsonSerializer.Serialize(periodKeys)),
                new Microsoft.Data.SqlClient.SqlParameter("@tables", System.Text.Json.JsonSerializer.Serialize(source.TableIds)))
            .ToListAsync(ct).ConfigureAwait(false);

        return string.Join('|', rows.Select(r => r.Value).Order(StringComparer.Ordinal));
    }

    /// <summary>Рядок токена чинності відбитка стану джерела.</summary>
    private sealed record TokenRow(string Value);

    /// <summary>Рядок відбитка стану джерела: <c>R</c> — штамп рядків періоду, <c>F</c> — один розрахунковий результат.</summary>
    private sealed record SourceStateRow(int Period, string Kind, string Value, long Instance);
}
