using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IRuleCoverageReader"/>.</summary>
/// <remarks>
/// ⚠ Сирий SQL: кількість колонок групування залежить від правил, і форму результату
/// EF наперед не знає. Кожна колонка — <c>LEFT JOIN doc.CellValue</c> пошуком по
/// первинному ключу <c>(PeriodKey, TableRowId, ColumnDefId)</c>; <c>PeriodKey</c> стоїть
/// у кожному предикаті партиційованих таблиць (урок <c>WR-05</c>).
/// </remarks>
public sealed class RuleCoverageReader(EcrDbContext db) : IRuleCoverageReader
{
    /// <inheritdoc />
    public Task<IReadOnlyList<RuleCoverageCombination>> ReadAsync(
        IReadOnlyList<int> tableDefIds,
        IReadOnlyList<int> columnDefIds,
        IReadOnlyCollection<int> projectIds,
        int periodFrom,
        int periodTo,
        int limit,
        CancellationToken ct)
        => ReadAsync(tableDefIds, columnDefIds, projectIds, periodFrom, periodTo, limit, int.MaxValue, [], ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RuleCoverageCombination>> ReadAsync(
        IReadOnlyList<int> tableDefIds,
        IReadOnlyList<int> columnDefIds,
        IReadOnlyCollection<int> projectIds,
        int periodFrom,
        int periodTo,
        int limit,
        int storedFrom,
        IReadOnlyCollection<string> rowKeys,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowKeys);
        ArgumentNullException.ThrowIfNull(tableDefIds);
        ArgumentNullException.ThrowIfNull(columnDefIds);
        ArgumentNullException.ThrowIfNull(projectIds);

        // Порожній набір проєктів — жодного рядка (аудит S7), а не «без фільтра».
        if (tableDefIds.Count == 0 || projectIds.Count == 0)
        {
            return [];
        }

        var select = new StringBuilder();
        var joins = new StringBuilder();
        var group = new List<string>();
        for (var i = 0; i < columnDefIds.Count; i++)
        {
            var c = $"c{i.ToString(CultureInfo.InvariantCulture)}";
            select.Append(CultureInfo.InvariantCulture, $"{c}.ValueString, {c}.ValueNumeric, {c}.ValueRegistryEntryId, {c}.ValueBool, ");
            joins.Append(CultureInfo.InvariantCulture, $"""
                LEFT JOIN doc.CellValue {c}
                  ON {c}.PeriodKey = r.PeriodKey AND {c}.TableRowId = r.Id AND {c}.ColumnDefId = @col{i}

                """);
            group.Add($"{c}.ValueString, {c}.ValueNumeric, {c}.ValueRegistryEntryId, {c}.ValueBool");
        }

        // ✎ R3 F2 (AC-10): ознака «запис є» колонок статусу і ключ рядка з власними дефолтами — у кінці вибірки.
        var storedCount = Math.Max(0, columnDefIds.Count - Math.Min(storedFrom, columnDefIds.Count));
        for (var i = columnDefIds.Count - storedCount; i < columnDefIds.Count; i++)
        {
            var c = $"c{i.ToString(CultureInfo.InvariantCulture)}";
            var expression = $"CASE WHEN {c}.TableRowId IS NULL THEN 0 ELSE 1 END";
            select.Append(CultureInfo.InvariantCulture, $"{expression}, ");
            group.Add(expression);
        }

        var keyed = rowKeys.Count > 0;
        if (keyed)
        {
            // ⚠ Підзапит у GROUP BY заборонено — ключі приєднуються LEFT JOIN-ом (типізовано, як RowKey nvarchar(100)).
            select.Append("dk.k, ");
            group.Add("dk.k");
            joins.Append("""
                LEFT JOIN OPENJSON(@keys) WITH (k nvarchar(100) '$') dk
                  ON dk.k = r.RowKey

                """);
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        // Живі рядки (IsDeleted = 0) — ті самі, що бачить прогін (RowStore.RowsQuery).
        // ⛔ Фільтр проєктів — у самому запиті, до GROUP BY (аудит S7): і значення, і
        // лічильники RowsCount/Documents, і ознака обрізання рахуються лише по документах
        // проєктів, які користувач може читати. Постфільтр у обробнику тут неможливий —
        // комбінація вже зведена з рядків різних проєктів.
        command.CommandText = $"""
            SELECT TOP (@take) {select}COUNT_BIG(*) AS RowsCount, COUNT(DISTINCT ti.DocumentId) AS Documents
              FROM doc.TableInstance ti
              JOIN doc.Document d
                ON d.Id = ti.DocumentId
               AND d.ProjectId IN (SELECT CAST(p.value AS int) FROM OPENJSON(@projects) p)
              JOIN doc.TableRow r
                ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
            {joins}
             WHERE ti.PeriodKey BETWEEN @from AND @to
               AND ti.TableDefId IN (SELECT CAST(j.value AS int) FROM OPENJSON(@tables) j)
            {(group.Count == 0 ? string.Empty : "GROUP BY " + string.Join(", ", group))}
             ORDER BY RowsCount DESC
            """;

        command.Parameters.AddWithValue("@take", limit + 1);
        command.Parameters.AddWithValue("@from", periodFrom);
        command.Parameters.AddWithValue("@to", periodTo);
        command.Parameters.AddWithValue("@tables", JsonSerializer.Serialize(tableDefIds));
        command.Parameters.AddWithValue("@projects", JsonSerializer.Serialize(projectIds));
        if (keyed)
        {
            command.Parameters.AddWithValue("@keys", JsonSerializer.Serialize(rowKeys));
        }
        for (var i = 0; i < columnDefIds.Count; i++)
        {
            command.Parameters.AddWithValue($"@col{i.ToString(CultureInfo.InvariantCulture)}", columnDefIds[i]);
        }

        var result = new List<RuleCoverageCombination>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var tail = columnDefIds.Count * 4;
            var extra = storedCount + (keyed ? 1 : 0);
            var rows = reader.GetInt64(tail + extra);
            if (rows == 0)
            {
                // Агрегат без GROUP BY над порожньою вибіркою дає один нульовий рядок.
                continue;
            }

            var values = new CellValueData?[columnDefIds.Count];
            for (var i = 0; i < columnDefIds.Count; i++)
            {
                var o = i * 4;
                var value = new CellValueData
                {
                    ValueString = reader.IsDBNull(o) ? null : reader.GetString(o),
                    ValueNumeric = reader.IsDBNull(o + 1) ? null : reader.GetDecimal(o + 1),
                    ValueRegistryEntryId = reader.IsDBNull(o + 2) ? null : Convert.ToInt64(reader.GetValue(o + 2), CultureInfo.InvariantCulture), // колонка int, властивість long
                    ValueBool = reader.IsDBNull(o + 3) ? null : reader.GetBoolean(o + 3),
                };
                values[i] = value is { ValueString: null, ValueNumeric: null, ValueRegistryEntryId: null, ValueBool: null }
                    ? null
                    : value;
            }

            bool[]? stored = null;
            if (storedCount > 0)
            {
                stored = new bool[storedCount];
                for (var s = 0; s < storedCount; s++)
                {
                    stored[s] = reader.GetInt32(tail + s) == 1;
                }
            }

            var rowKey = keyed && !reader.IsDBNull(tail + storedCount) ? reader.GetString(tail + storedCount) : null;
            result.Add(new RuleCoverageCombination(values, rows, reader.GetInt32(tail + extra + 1), stored, rowKey));
        }

        return result;
    }
}
