// src/Ecr.Infrastructure/Jobs/DocumentRecalcMarks.cs
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-recalc-coalesce: довговічні позначки «документ × період треба перерахувати» (<c>itg.DocumentRecalcMark</c>,
/// <see cref="Ecr.Domain.Entities.Integration.DocumentRecalcMark"/>).
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Власне з'єднання з пулу на кожен виклик, а не контекст задачі: позначку знімає завершення прогону (і провал, і
/// відкладення), коли контекст задачі може бути з розірваним з'єднанням чи брудним трекером.
/// </para>
/// <para>⚠ Час — годинник СУБД (<c>SYSUTCDATETIME()</c>) і для запису, і для віку у <see cref="ClaimStaleAsync"/>.</para>
/// </remarks>
public static class DocumentRecalcMarks
{
    /// <summary>Піднімає позначку періодів документа; повертає ревізію кожного.</summary>
    /// <param name="connectionString">Рядок з'єднання.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periods">Періоди (<c>yyyyMM</c>).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Період → ревізія, яку поставив цей виклик.</returns>
    public static async Task<IReadOnlyDictionary<int, long>> MarkAsync(
        string connectionString, long documentId, IReadOnlyCollection<int> periods, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periods);
        var result = new Dictionary<int, long>();
        if (periods.Count == 0)
        {
            return result;
        }

        await using var connection = await OpenAsync(connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        command.CommandText = "SET NOCOUNT ON;\n" + MarkSql;
        foreach (var parameter in MarkParameters(documentId, periods))
        {
            command.Parameters.Add(parameter);
        }

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await ReadMarksAsync(reader, result, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// ✎ Стеля звернень задачі формул: позначка разом зі взяттям лока документа, ОДНИМ зверненням
    /// (<see cref="SqlDistributedLock.AcquireAsync(string, string, TimeSpan, SqlLockSideBatch?, CancellationToken)"/>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periods">Періоди.</param>
    /// <param name="revisions">Сюди — період → ревізія, поставлена цим зверненням.</param>
    internal static SqlLockSideBatch MarkBatch(long documentId, IReadOnlyCollection<int> periods, Dictionary<int, long> revisions)
        => new(MarkSql, () => MarkParameters(documentId, periods), (reader, ct) => ReadMarksAsync(reader, revisions, ct));

    /// <summary>Зняття своїх позначок разом зі звільненням лока, ОДНИМ зверненням.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="revisions">Період → ревізія з <see cref="MarkBatch"/>.</param>
    internal static SqlLockSideBatch ClearBatch(long documentId, IReadOnlyDictionary<int, long> revisions)
        => new(ClearSql, () => ClearParameters(documentId, revisions));

    // ⚠ HOLDLOCK: два MERGE однієї пари (прогін і задача, що чекає) не вставляють рядок двічі (PK).
    private const string MarkSql = """
        MERGE itg.DocumentRecalcMark WITH (HOLDLOCK) AS t
        USING (SELECT DISTINCT CAST([value] AS int) AS PeriodKey FROM OPENJSON(@markPeriods)) AS s
           ON t.DocumentId = @markDoc AND t.PeriodKey = s.PeriodKey
        WHEN MATCHED THEN UPDATE SET Revision = t.Revision + 1, MarkedAt = SYSUTCDATETIME()
        WHEN NOT MATCHED THEN INSERT (DocumentId, PeriodKey, Revision, MarkedAt)
             VALUES (@markDoc, s.PeriodKey, 1, SYSUTCDATETIME())
        OUTPUT inserted.PeriodKey, inserted.Revision;
        """;

    private const string ClearSql = """
        DELETE t FROM itg.DocumentRecalcMark AS t
        JOIN OPENJSON(@clearMarks) WITH (p int '$.p', r bigint '$.r') AS m ON t.PeriodKey = m.p AND t.Revision = m.r
        WHERE t.DocumentId = @clearDoc;
        """;

    private static SqlParameter[] MarkParameters(long documentId, IReadOnlyCollection<int> periods)
        =>
        [
            new("@markDoc", SqlDbType.BigInt) { Value = documentId },
            new("@markPeriods", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(periods.Distinct()) },
        ];

    private static SqlParameter[] ClearParameters(long documentId, IReadOnlyDictionary<int, long> revisions)
        =>
        [
            new("@clearDoc", SqlDbType.BigInt) { Value = documentId },
            new("@clearMarks", SqlDbType.NVarChar, -1)
            {
                Value = JsonSerializer.Serialize(revisions.Select(kv => new { p = kv.Key, r = kv.Value })),
            },
        ];

    private static async Task ReadMarksAsync(SqlDataReader reader, Dictionary<int, long> into, CancellationToken ct)
    {
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            into[reader.GetInt32(0)] = reader.GetInt64(1);
        }
    }

    /// <summary>Знімає позначки, що досі мають ревізію, поставлену цим прогоном.</summary>
    /// <param name="connectionString">Рядок з'єднання.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="revisions">Період → ревізія з <see cref="MarkAsync"/>.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки знято. Менше за поставлене — позначку підняли під час прогону.</returns>
    public static async Task<int> ClearOwnAsync(
        string connectionString, long documentId, IReadOnlyDictionary<int, long> revisions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(revisions);
        if (revisions.Count == 0)
        {
            return 0;
        }

        await using var connection = await OpenAsync(connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = ClearSql;
        foreach (var parameter in ClearParameters(documentId, revisions))
        {
            command.Parameters.Add(parameter);
        }

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Позначки, старші за <paramref name="olderThan"/> (кандидати на відновлення).</summary>
    /// <param name="connectionString">Рядок з'єднання.</param>
    /// <param name="olderThan">Вік позначки.</param>
    /// <param name="max">Скільки щонайбільше за раз.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Позначки за документом.</returns>
    public static async Task<IReadOnlyList<DocumentRecalcMarkRow>> FindStaleAsync(
        string connectionString, TimeSpan olderThan, int max, CancellationToken ct)
    {
        await using var connection = await OpenAsync(connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (@max) DocumentId, PeriodKey, Revision FROM itg.DocumentRecalcMark
            WHERE MarkedAt < DATEADD(millisecond, -@ageMs, SYSUTCDATETIME())
              AND APPLOCK_TEST(N'public', CONCAT(@lockPrefix, DocumentId), N'Exclusive', N'Session') = 1
            ORDER BY MarkedAt, DocumentId, PeriodKey;
            """;
        // ⛔ L-огляд #1307 (LOW): позначки живих прогонів (лок документа зайнятий — довгий прогін) не займають вибірку:
        // інакше 500 найстаріших під живими локами назавжди заступали б новіші сироти.
        command.Parameters.Add("@lockPrefix", SqlDbType.NVarChar, 64).Value = RecalculationDocumentLock.Resource(0)[..^1];
        command.Parameters.Add("@max", SqlDbType.Int).Value = max;
        command.Parameters.Add("@ageMs", SqlDbType.Int).Value = (int)Math.Min(int.MaxValue, olderThan.TotalMilliseconds);

        var rows = new List<DocumentRecalcMarkRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new DocumentRecalcMarkRow(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2)));
        }

        return rows;
    }

    /// <summary>
    /// Забирає позначки документа, що лишились без прогону: лише під локом документа (ніхто не рахує), лише ті ж ревізії.
    /// </summary>
    /// <param name="connectionString">Рядок з'єднання.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="seen">Позначки, які бачив <see cref="FindStaleAsync"/>.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Забрані періоди; порожньо — документ рахують зараз або позначку вже оновили.</returns>
    /// <remarks>
    /// ⛔ Лок — негайна спроба: зайнятий означає, що прогін живий (у цьому чи іншому процесі), і його завершення само
    /// розбудить чи зніме позначку. Два прибиральники (два інстанси) не заберуть одне двічі: лок + <c>DELETE … OUTPUT</c>.
    /// </remarks>
    public static async Task<IReadOnlyList<int>> ClaimStaleAsync(
        string connectionString, long documentId, IReadOnlyCollection<DocumentRecalcMarkRow> seen, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(seen);
        var free = await SqlDistributedLock
            .TryAcquireAsync(connectionString, RecalculationDocumentLock.Resource(documentId), ct)
            .ConfigureAwait(false);
        if (free is null)
        {
            return [];
        }

        try
        {
            return await ClaimUnderLockAsync(connectionString, documentId, seen, ct).ConfigureAwait(false);
        }
        finally
        {
            // ⛔ L-огляд #1307 (LOW): той самий шлях звільнення, що в прогону, — задачі документа, що запаркувались, поки
            // лок тримав прибиральник, будяться одразу, а не за запобіжником.
            await free.DisposeAsync().ConfigureAwait(false);
            DocumentRecalcWaiters.Release(documentId);
        }
    }

    private static async Task<IReadOnlyList<int>> ClaimUnderLockAsync(
        string connectionString, long documentId, IReadOnlyCollection<DocumentRecalcMarkRow> seen, CancellationToken ct)
    {
        await using var connection = await OpenAsync(connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE t OUTPUT deleted.PeriodKey
            FROM itg.DocumentRecalcMark AS t
            JOIN OPENJSON(@marks) WITH (p int '$.p', r bigint '$.r') AS m ON t.PeriodKey = m.p AND t.Revision = m.r
            WHERE t.DocumentId = @doc;
            """;
        command.Parameters.Add("@doc", SqlDbType.BigInt).Value = documentId;
        command.Parameters.Add("@marks", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(
            seen.Where(s => s.DocumentId == documentId).Select(s => new { p = s.PeriodKey, r = s.Revision }));

        var claimed = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            claimed.Add(reader.GetInt32(0));
        }

        claimed.Sort();
        return claimed;
    }

    /// <summary>Ставить позначку знову (відновлення не вдалося поставити) — наступний прохід спробує ще раз.</summary>
    /// <param name="connectionString">Рядок з'єднання.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    public static Task RestoreAsync(string connectionString, long documentId, int periodKey, CancellationToken ct)
        => MarkAsync(connectionString, documentId, [periodKey], ct);

    /// <summary>Власне з'єднання з пулу до бази застосунку (рядок з'єднання <c>EcrDbContext</c>).</summary>
    private static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken ct)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>Позначка (<see cref="DocumentRecalcMarks.FindStaleAsync"/>).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Revision">Ревізія, яку бачили.</param>
public sealed record DocumentRecalcMarkRow(long DocumentId, int PeriodKey, long Revision);
