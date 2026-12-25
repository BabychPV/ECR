using Ecr.Application.Common;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Читання <c>aud.ConsistencyIssue</c> прямим ADO.</summary>
/// <remarks>
/// ⚠ Та сама причина, що й у <see cref="AuditReader"/>: таблиці <c>aud.*</c>
/// живуть поза моделлю EF (журнал append-only, обліковий запис застосунку має
/// на ньому лише <c>INSERT</c> і <c>SELECT</c>). Сама задача
/// <c>ConsistencyCheckJob</c> пише туди теж сирим <c>MERGE</c>, не через
/// <c>DbSet</c>, — читач мусить бути з нею з одного боку межі.
/// </remarks>
public sealed class ConsistencyIssueReader(EcrDbContext db) : IConsistencyIssueReader
{
    /// <inheritdoc />
    public async Task<ConsistencyIssuePage> ReadIssuesAsync(
        string? ruleCode, bool openOnly, byte? severity, string? query, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⚠ Курсор іде ВНИЗ (`Id < @before`), бо й порядок спадний: журнал
        // читають із кінця — «що знайшлося цієї ночі», а не «що знайшлося
        // першого дня». Початок відліку — `long.MaxValue`, а не 0: із нулем
        // перша сторінка була б порожня завжди.
        //
        // ⚠ `TOP (@take)` бере на один більше за розмір сторінки — рівно так
        // само, як `AuditReader`: це і є ознака «є ще», без окремого COUNT.
        command.CommandText = $"""
            SELECT TOP (@take)
                   Id, DetectedAt, Severity, RuleCode, EntityType, EntityId,
                   Message, ResolvedAt, ResolvedByUserId, PeriodKey
              FROM aud.ConsistencyIssue
             WHERE Id < @before
                   {(ruleCode is null ? string.Empty : "AND RuleCode = @ruleCode")}
                   {(openOnly ? "AND ResolvedAt IS NULL" : string.Empty)}
                   {(severity is null ? string.Empty : "AND Severity = @severity")}
                   {(query is null ? string.Empty : QueryPredicate)}
             ORDER BY Id DESC;
            """;

        command.Parameters.AddWithValue("@take", page.Limit + 1);
        command.Parameters.AddWithValue("@before", DecodeBefore(page.Cursor));
        if (ruleCode is not null)
        {
            command.Parameters.AddWithValue("@ruleCode", ruleCode);
        }

        if (severity is not null)
        {
            command.Parameters.AddWithValue("@severity", severity.Value);
        }

        if (query is not null)
        {
            command.Parameters.AddWithValue("@q", "%" + EscapeLike(query) + "%");
        }

        var rows = new List<(long Id, ConsistencyIssueView View)>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);

                rows.Add((
                    id,
                    new ConsistencyIssueView(
                        id,
                        DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                        reader.GetByte(2),
                        reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetInt64(5),
                        reader.GetString(6),
                        reader.IsDBNull(7)
                            ? null
                            : DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
                        reader.IsDBNull(8) ? null : reader.GetInt32(8),
                        PeriodKey: reader.IsDBNull(9) ? null : reader.GetInt32(9))));
            }
        }

        var hasMore = rows.Count > page.Limit;
        var items = rows.Take(page.Limit).Select(r => r.View).ToList();

        // ⚠ Лічильники — за тими самими фільтрами, КРІМ ваги: вкладки ваги на
        // екрані мають показувати, скільки було б у кожній, а не нулі в усіх,
        // крім обраної. Журнал системний (право `System.ViewHealth`), стеля
        // знахідок за прохід — тисяча: один агрегат, без індексу.
        await using var totalsCommand = connection.CreateCommand();
        totalsCommand.CommandText = $"""
            SELECT COALESCE(SUM(CASE WHEN Severity = 1 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN Severity = 2 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN Severity = 3 THEN 1 ELSE 0 END), 0),
                   COUNT(*)
              FROM aud.ConsistencyIssue
             WHERE 1 = 1
                   {(ruleCode is null ? string.Empty : "AND RuleCode = @ruleCode")}
                   {(openOnly ? "AND ResolvedAt IS NULL" : string.Empty)}
                   {(query is null ? string.Empty : QueryPredicate)};
            """;
        if (ruleCode is not null)
        {
            totalsCommand.Parameters.AddWithValue("@ruleCode", ruleCode);
        }

        if (query is not null)
        {
            totalsCommand.Parameters.AddWithValue("@q", "%" + EscapeLike(query) + "%");
        }

        ConsistencySeverityTotals totals;
        int allMatching;
        await using (var totalsReader = await totalsCommand.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await totalsReader.ReadAsync(ct).ConfigureAwait(false);
            totals = new ConsistencySeverityTotals(
                Info: totalsReader.GetInt32(0),
                Warnings: totalsReader.GetInt32(1),
                Errors: totalsReader.GetInt32(2));
            allMatching = totalsReader.GetInt32(3);
        }

        var totalCount = severity switch
        {
            1 => totals.Info,
            2 => totals.Warnings,
            3 => totals.Errors,
            _ => allMatching,
        };

        return new ConsistencyIssuePage(
            items,
            hasMore ? Cursor.Encode(rows[page.Limit - 1].Id) : null,
            totalCount,
            totals);
    }

    /// <inheritdoc />
    public async Task<ConsistencySummary> ReadSummaryAsync(bool openOnly, CancellationToken ct)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⚠ Один прохід по таблиці, без індексу: стеля знахідок за прохід —
        // тисяча, і журнал читає лише `System.ViewHealth`. `Total` рахується
        // окремо від трьох відомих ваг, щоб невідома вага (якщо правило
        // колись її введе) не зникла зі суми мовчки.
        command.CommandText = $"""
            SELECT COALESCE(SUM(CASE WHEN Severity = 1 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN Severity = 2 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN Severity = 3 THEN 1 ELSE 0 END), 0),
                   COUNT(*),
                   MAX(DetectedAt)
              FROM aud.ConsistencyIssue
             WHERE 1 = 1
                   {(openOnly ? "AND ResolvedAt IS NULL" : string.Empty)};
            """;

        ConsistencySummary summary;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);

            summary = new ConsistencySummary(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.IsDBNull(4) ? null : DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc));
        }

        return summary with { LastRun = await LastRunAsync(connection, ct).ConfigureAwait(false) };
    }

    /// <summary>
    /// Останній завершений прогін перевірки з правилами з деталей (<c>checks</c>, ✎ 24.11).
    /// </summary>
    /// <remarks>
    /// ⚠ Код задачі — <c>ConsistencyCheckJob.Code</c> (<c>consistency-check</c>). Деталі — JSON, який пише задача; старі
    /// (без <c>checks</c>) чи нерозбірні дають порожній перелік, а не відмову екрана.
    /// </remarks>
    private static async Task<ConsistencyLastRun?> LastRunAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (1) StartedAt, FinishedAt, Status, DetailsJson
              FROM itg.MaintenanceRun
             WHERE JobCode = N'consistency-check' AND FinishedAt IS NOT NULL
             ORDER BY Id DESC;
            """;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new ConsistencyLastRun(
            DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
            DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
            reader.GetString(2),
            ParseChecks(reader.IsDBNull(3) ? null : reader.GetString(3)));
    }

    /// <summary>Масив <c>checks</c> деталей прогону; що не розбирається — порожньо.</summary>
    /// <param name="details">Деталі прогону.</param>
    /// <returns>Правила прогону в порядку запису.</returns>
    internal static IReadOnlyList<ConsistencyCheckTally> ParseChecks(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return [];
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(details);
            if (!document.RootElement.TryGetProperty("checks", out var checks)
                || checks.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<ConsistencyCheckTally>();
            foreach (var check in checks.EnumerateArray())
            {
                if (check.TryGetProperty("code", out var code) && code.ValueKind == System.Text.Json.JsonValueKind.String
                    && check.TryGetProperty("found", out var found) && found.TryGetInt32(out var count))
                {
                    result.Add(new ConsistencyCheckTally(
                        code.GetString()!,
                        count,
                        !check.TryGetProperty("complete", out var complete)
                        || complete.ValueKind != System.Text.Json.JsonValueKind.False,
                        check.TryGetProperty("skipped", out var skipped)
                        && skipped.ValueKind == System.Text.Json.JsonValueKind.True));
                }
            }

            return result;
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Лише КОДИ й ідентифікатори для рішення про видимість: жодного значення комірки
    /// (<c>doc.CellValue</c> читається не далі рядка), жодної назви. Один запит на тип
    /// сутності, і його розмір обмежений сторінкою (<c>Take</c> = кількість ключів).
    /// ⚠ <c>doc.CellValue.EntityId</c> — це <c>TableRowId</c>, а не комірка: колонка не
    /// визначається (в рядку може бути кілька осиротілих комірок). <c>doc.TableRow</c>
    /// (<c>BROKEN_FK</c>) — екземпляра таблиці вже немає, документ невідомий; <c>itg.ArchiveRun</c>
    /// не має місця в структурі документа. Для них — порожньо.
    /// </remarks>
    public async Task<IReadOnlyDictionary<(string EntityType, long EntityId), ConsistencyLocation>> ResolveLocationsAsync(
        IReadOnlyCollection<(string EntityType, long EntityId, int? PeriodKey)> entities, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entities);

        var result = new Dictionary<(string EntityType, long EntityId), ConsistencyLocation>();

        // ⛔ N1-05: `doc.TableRow` партиційована за `PeriodKey` — пошук за самим `Id` читав усі партиції. Знахідка
        // тепер несе період (пише `ConsistencyCheckJob`), і рядок шукається за `(PeriodKey, Id)`: одна партиція на
        // період. Знахідки без періоду (записані до N1-05) — безпечний запасний шлях: пошук за `Id`, як було.
        var cellRefs = entities.Where(e => e.EntityType == "doc.CellValue").ToList();

        var seekPairs = cellRefs
            .Where(e => e.PeriodKey is not null)
            .Select(e => (RowId: e.EntityId, Period: e.PeriodKey!.Value))
            .ToHashSet();

        var legacyRowIds = cellRefs
            .Where(e => e.PeriodKey is null)
            .Select(e => e.EntityId)
            .Distinct()
            .ToList();

        var rowLocations = new List<RowLocationRow>();

        if (seekPairs.Count > 0)
        {
            var seekIds = seekPairs.Select(p => p.RowId).Distinct().ToList();
            var seekPeriods = seekPairs.Select(p => p.Period).Distinct().ToList();

            var found = await ReadRowLocationsAsync(
                    db.TableRows.AsNoTracking()
                        .Where(row => seekPeriods.Contains(row.PeriodKeyValue) && seekIds.Contains(row.Id)),
                    seekIds.Count,
                    ct)
                .ConfigureAwait(false);

            // Декартів добуток «періоди × id» міг зачепити рядок чужого періоду з тим самим Id: лишаються лише
            // справжні пари знахідок.
            rowLocations.AddRange(found.Where(r => seekPairs.Contains((r.RowId, r.PeriodKeyValue))));
        }

        if (legacyRowIds.Count > 0)
        {
            rowLocations.AddRange(await ReadRowLocationsAsync(
                    db.TableRows.AsNoTracking().Where(row => legacyRowIds.Contains(row.Id)),
                    legacyRowIds.Count,
                    ct)
                .ConfigureAwait(false));
        }

        foreach (var r in rowLocations)
        {
            result[("doc.CellValue", r.RowId)] = new ConsistencyLocation(
                r.ProjectId,
                r.TemplateVersionId,
                r.PeriodKeyValue,
                r.SheetDefId,
                r.TableDefId,
                new ConsistencyIssueWhere(r.DocumentId, r.BusinessKey, r.SheetCode, r.TableCode, r.RowKey, null));
        }

        var columnIds = entities
            .Where(e => e.EntityType == "cfg.ColumnDef" && e.EntityId <= int.MaxValue)
            .Select(e => (int)e.EntityId)
            .Distinct()
            .ToList();

        if (columnIds.Count > 0)
        {
            var columns = await (
                from column in db.ColumnDefs.AsNoTracking()
                where columnIds.Contains(column.Id)
                join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                orderby column.Id
                select new
                {
                    ColumnId = column.Id,
                    ColumnCode = column.Code,
                    TableDefId = table.Id,
                    TableCode = table.Code,
                    SheetDefId = sheet.Id,
                    SheetCode = sheet.Code,
                    sheet.TemplateVersionId,
                })
                .Take(columnIds.Count)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var c in columns)
            {
                result[("cfg.ColumnDef", c.ColumnId)] = new ConsistencyLocation(
                    null,
                    c.TemplateVersionId,
                    null,
                    c.SheetDefId,
                    c.TableDefId,
                    new ConsistencyIssueWhere(null, null, c.SheetCode, c.TableCode, null, c.ColumnCode));
            }
        }

        return result;
    }

    /// <summary>Місце рядка документа: коди й ідентифікатори для рішення про видимість.</summary>
    private sealed record RowLocationRow(
        long RowId,
        int PeriodKeyValue,
        string RowKey,
        long DocumentId,
        string BusinessKey,
        int ProjectId,
        int TemplateVersionId,
        int SheetDefId,
        string SheetCode,
        int TableDefId,
        string TableCode);

    /// <summary>Розкладає вже відфільтровані рядки на документ, аркуш і таблицю — одним запитом.</summary>
    private async Task<List<RowLocationRow>> ReadRowLocationsAsync(
        IQueryable<Ecr.Domain.Entities.Documents.TableRow> rows, int take, CancellationToken ct)
        => await (
            from row in rows
            join instance in db.TableInstances.AsNoTracking()
                on new { row.PeriodKeyValue, Id = row.TableInstanceId }
                equals new { instance.PeriodKeyValue, instance.Id }
            join document in db.Documents.AsNoTracking() on instance.DocumentId equals document.Id
            join table in db.TableDefs.AsNoTracking() on instance.TableDefId equals table.Id
            join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
            orderby row.Id
            select new RowLocationRow(
                row.Id,
                row.PeriodKeyValue,
                row.RowKeyValue,
                document.Id,
                document.BusinessKey,
                document.ProjectId,
                // ✎ RPT-STABLE B2: версія рядка - версія ВЛАСНОГО аркуша екземпляра (шкала за період), не чинна версія проєкту.
                sheet.TemplateVersionId,
                sheet.Id,
                sheet.Code,
                table.Id,
                table.Code))
            .Take(take)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>
    /// The search: text, code of a rule or number of an entity. ⛔ In the envelope of a text only the arguments are searched, EXCEPT the
    /// numbers of documents (<c>documentId</c>, <c>sourceDocumentId</c>): a reader who is shown a dash must not confirm the number.
    /// </summary>
    private const string QueryPredicate = """
        AND ((ISJSON(Message) = 0 AND RuleCode <> N'PERMIT_HISTORY_STALE_VERSION' AND Message LIKE @q ESCAPE N'\')
             OR (ISJSON(Message) = 1 AND EXISTS (
                    SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(Message) = 1 THEN Message ELSE N'{}' END, N'$.p')
                     WHERE [key] NOT IN (N'documentId', N'sourceDocumentId') AND NOT (RuleCode = N'RECALCULATION_UNREADABLE' AND [key] = N'key')
                       AND [value] LIKE @q ESCAPE N'\'))
             OR RuleCode LIKE @q ESCAPE N'\'
             OR CAST(EntityId AS nvarchar(20)) LIKE @q ESCAPE N'\')
        """;

    /// <summary>Екранує <c>% _ [ \</c>, щоб підрядок шукався буквально.</summary>
    private static string EscapeLike(string value)
        => value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal);

    /// <summary>
    /// Межа спадного курсора: <c>long.MaxValue</c> на першій сторінці.
    /// </summary>
    /// <remarks>
    /// ⛔ <see cref="Cursor.Decode"/> віддає <c>0</c> і на порожньому, і на
    /// зіпсованому курсорі — це правильно для ЗРОСТАЮЧОГО порядку, де нуль
    /// означає «з початку». Тут порядок спадний, і нуль означав би «раніше за
    /// найперший рядок», тобто порожню відповідь назавжди. Перетворення живе
    /// в одному місці саме тому, що помилка мовчазна: сторінка просто порожня.
    /// </remarks>
    private static long DecodeBefore(string? cursor)
    {
        var decoded = Cursor.Decode(cursor);

        return decoded == 0 ? long.MaxValue : decoded;
    }
}
