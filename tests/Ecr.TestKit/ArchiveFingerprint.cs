using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.TestKit;

/// <summary>Відбиток однієї групи рядків: таблиця × період.</summary>
/// <param name="Table">Таблиця <c>схема.ім'я</c>.</param>
/// <param name="PeriodKey">Період (<c>PeriodKey</c>; для <c>itg.ArchiveRun</c> — <c>FromPeriodKey</c>); <c>null</c> — у таблиці
/// колонки періоду немає, уся таблиця — одна група.</param>
/// <param name="Count"><c>COUNT_BIG(*)</c>.</param>
/// <param name="Checksum"><c>CHECKSUM_AGG(BINARY_CHECKSUM(*))</c>.</param>
/// <param name="Sha256">SHA-256 упорядкованих SHA-256 рядків (<c>HASHBYTES('SHA2_256', рядок FOR JSON)</c>), hex.</param>
public sealed record ArchiveFingerprintBucket(string Table, int? PeriodKey, long Count, int? Checksum, string Sha256);

/// <summary>Розбіжність двох відбитків.</summary>
/// <param name="Table">Таблиця.</param>
/// <param name="PeriodKey">Період групи (<c>null</c> — уся таблиця).</param>
/// <param name="Measure"><c>table</c>, <c>COUNT_BIG</c>, <c>CHECKSUM_AGG</c> або <c>SHA-256</c>.</param>
/// <param name="Before">Значення до.</param>
/// <param name="After">Значення після.</param>
public sealed record ArchiveFingerprintDiff(string Table, int? PeriodKey, string Measure, string Before, string After)
{
    /// <inheritdoc />
    public override string ToString()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{Table} період {(PeriodKey?.ToString(CultureInfo.InvariantCulture) ?? "(уся таблиця)")}: {Measure} {Before} → {After}");
}

/// <summary>Знімок відбитка.</summary>
/// <param name="Tables">Усі охоплені таблиці (зокрема порожні).</param>
/// <param name="Buckets">Групи таблиця × період.</param>
/// <param name="Notes">Явні застереження: колонки, які <c>BINARY_CHECKSUM</c> не бачить або які перетворено для
/// <c>FOR JSON</c>. Порожньо — кожна колонка в усіх трьох мірах як є.</param>
public sealed record ArchiveFingerprintSnapshot(
    IReadOnlyList<string> Tables,
    IReadOnlyList<ArchiveFingerprintBucket> Buckets,
    IReadOnlyList<string> Notes);

/// <summary>
/// ✎ project-window етап 7, порція 2 (P0): відбиток архіву — доказ вимоги власника «дані <c>arc.*</c> змінює лише явне
/// перенесення повністю готового року». <see cref="CaptureAsync(string, CancellationToken, IReadOnlyList{string}?)"/> бере
/// КОЖНУ таблицю схеми <c>arc</c> з <c>sys.tables</c> у момент виклику (нові таблиці, напр. знімок розрахунку, охоплюються
/// самі) і <c>itg.ArchiveRun</c>; <see cref="AssertUnchanged"/> звіряє два знімки, за потреби — крім одного року.
/// </summary>
/// <remarks>
/// <para>
/// Міри на групу таблиця × <c>PeriodKey</c> (колонки немає — уся таблиця одна група): <c>COUNT_BIG(*)</c>,
/// <c>CHECKSUM_AGG(BINARY_CHECKSUM(*))</c> і сильний хеш — SHA-256 рядка
/// (<c>HASHBYTES('SHA2_256', (SELECT … FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES))</c>), упорядкованих за
/// періодом і хешем та злитих SHA-256 на клієнті потоком. Порядок за хешем рядка робить результат незалежним від фізичного
/// порядку (columnstore) без сортування за всіма колонками, повтори рядків рахуються; потік — це й є «порції»: пам'ять не
/// залежить від розміру таблиці.
/// </para>
/// <para>
/// Типи, з якими <c>BINARY_CHECKSUM</c>/<c>FOR JSON</c> працюють не напряму, обробляються явно й записуються в
/// <see cref="ArchiveFingerprintSnapshot.Notes"/>: <c>xml</c>, <c>text</c>, <c>ntext</c> → <c>nvarchar(max)</c>;
/// <c>image</c> → <c>varbinary(max)</c>; CLR (<c>hierarchyid</c>, <c>geometry</c>, <c>geography</c>, власні) →
/// <c>.ToString()</c>; <c>sql_variant</c> → базовий тип + текст. <c>BINARY_CHECKSUM</c> не бачить перших (а також
/// <c>geometry</c>/<c>geography</c>) — їх покриває лише SHA-256, і це сказано в застереженні. Невідомий збій
/// перетворення не ковтається — виняток.
/// </para>
/// </remarks>
public static class ArchiveFingerprint
{
    /// <summary>Журнал прогонів архівації: група — <c>FromPeriodKey</c>.</summary>
    public const string ArchiveRunTable = "itg.ArchiveRun";

    /// <summary>Внутрішній ключ групи «таблиця без періоду» (словник не приймає <c>null</c>).</summary>
    private const int NoPeriod = int.MinValue;

    /// <summary>Знімок окремим з'єднанням.</summary>
    /// <param name="connectionString">Тестова база.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="extraTables">Додаткові таблиці <c>схема.ім'я</c> (напр. гарячі <c>doc.*</c>).</param>
    /// <returns>Знімок.</returns>
    public static async Task<ArchiveFingerprintSnapshot> CaptureAsync(
        string connectionString, CancellationToken ct, IReadOnlyList<string>? extraTables = null)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return await CaptureAsync(connection, null, ct, extraTables).ConfigureAwait(false);
    }

    /// <summary>Знімок на відкритому з'єднанні (і, за потреби, в його транзакції — бачить свої незафіксовані зміни).</summary>
    /// <param name="connection">Відкрите з'єднання.</param>
    /// <param name="transaction">Транзакція з'єднання або <c>null</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="extraTables">Додаткові таблиці <c>схема.ім'я</c>.</param>
    /// <returns>Знімок.</returns>
    public static async Task<ArchiveFingerprintSnapshot> CaptureAsync(
        SqlConnection connection, SqlTransaction? transaction, CancellationToken ct, IReadOnlyList<string>? extraTables = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var extra = (extraTables ?? []).Append(ArchiveRunTable).ToList();
        var columns = await ColumnsAsync(connection, transaction, extra, ct).ConfigureAwait(false);
        var tables = columns.Select(c => c.Table).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        if (!tables.Any(t => t.StartsWith("arc.", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Відбиток архіву: у схемі arc жодної таблиці — база не та, що очікується.");
        }

        foreach (var name in extra.Where(n => !tables.Contains(n, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException($"Відбиток архіву: таблиці {name} у базі немає.");
        }

        var notes = new List<string>();
        var buckets = new List<ArchiveFingerprintBucket>();
        foreach (var table in tables)
        {
            var tableColumns = columns.Where(c => c.Table == table).ToList();
            var period = PeriodColumn(table, tableColumns);
            buckets.AddRange(await TableAsync(connection, transaction, table, tableColumns, period, notes, ct).ConfigureAwait(false));
        }

        return new ArchiveFingerprintSnapshot(tables, buckets, notes);
    }

    /// <summary>Розбіжності двох знімків; група року <paramref name="exceptYear"/> (за періодом) не звіряється.</summary>
    /// <param name="before">До.</param>
    /// <param name="after">Після.</param>
    /// <param name="exceptYear">Рік, якому дозволено змінитися; таблиці без періоду звіряються завжди.</param>
    /// <returns>Розбіжності; порожньо — однакові.</returns>
    public static IReadOnlyList<ArchiveFingerprintDiff> Diff(
        ArchiveFingerprintSnapshot before, ArchiveFingerprintSnapshot after, int? exceptYear = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var diffs = new List<ArchiveFingerprintDiff>();

        foreach (var table in before.Tables.Union(after.Tables, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var was = before.Tables.Contains(table, StringComparer.Ordinal);
            var now = after.Tables.Contains(table, StringComparer.Ordinal);
            if (was != now)
            {
                diffs.Add(new ArchiveFingerprintDiff(table, null, "table", was ? "є" : "немає", now ? "є" : "немає"));
            }
        }

        var left = before.Buckets.ToDictionary(b => (b.Table, b.PeriodKey));
        var right = after.Buckets.ToDictionary(b => (b.Table, b.PeriodKey));
        foreach (var key in left.Keys.Union(right.Keys).OrderBy(k => k.Table, StringComparer.Ordinal).ThenBy(k => k.PeriodKey))
        {
            if (exceptYear is { } year && key.PeriodKey is { } period && period / 100 == year)
            {
                continue;
            }

            var a = left.GetValueOrDefault(key);
            var b = right.GetValueOrDefault(key);
            Compare(diffs, key, "COUNT_BIG", Text(a?.Count ?? 0), Text(b?.Count ?? 0));
            Compare(diffs, key, "CHECKSUM_AGG", Text(a?.Checksum), Text(b?.Checksum));
            Compare(diffs, key, "SHA-256", a?.Sha256 ?? "—", b?.Sha256 ?? "—");
        }

        return diffs;
    }

    /// <summary>Падає з читабельним переліком (таблиця, період, міра), якщо знімки різняться поза <paramref name="exceptYear"/>.</summary>
    /// <param name="before">До.</param>
    /// <param name="after">Після.</param>
    /// <param name="exceptYear">Рік, якому дозволено змінитися.</param>
    public static void AssertUnchanged(ArchiveFingerprintSnapshot before, ArchiveFingerprintSnapshot after, int? exceptYear = null)
    {
        var diffs = Diff(before, after, exceptYear);
        if (diffs.Count > 0)
        {
            Assert.Fail(
                $"Відбиток архіву змінився{(exceptYear is { } y ? $" поза роком {y}" : string.Empty)} ({diffs.Count}):"
                + Environment.NewLine + string.Join(Environment.NewLine, diffs.Take(50).Select(d => "  " + d)));
        }
    }

    private static void Compare(
        List<ArchiveFingerprintDiff> diffs, (string Table, int? PeriodKey) key, string measure, string before, string after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            diffs.Add(new ArchiveFingerprintDiff(key.Table, key.PeriodKey, measure, before, after));
        }
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Text(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "—";

    private static string? PeriodColumn(string table, List<Column> columns)
    {
        var name = table == ArchiveRunTable ? "FromPeriodKey" : "PeriodKey";
        return columns.Any(c => c.Name == name && c.Type == "int") ? name : null;
    }

    private static async Task<List<ArchiveFingerprintBucket>> TableAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string table,
        List<Column> columns,
        string? period,
        List<string> notes,
        CancellationToken ct)
    {
        var from = Quote(table);
        var key = period is null ? "CAST(NULL AS int)" : $"t.{Q(period)}";
        var json = string.Join(", ", columns.Select(c => $"{JsonExpression(table, c, notes)} AS {Q(c.Name)}"));

        var counts = new Dictionary<int, (long Count, int? Checksum)>();
        await using (var command = Command(connection, transaction, $"""
            SELECT x.pk, COUNT_BIG(*) AS n, CHECKSUM_AGG(x.cs) AS cs
              FROM (SELECT {key} AS pk, BINARY_CHECKSUM(*) AS cs FROM {from} AS t) AS x
             GROUP BY x.pk;
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                counts[reader.IsDBNull(0) ? NoPeriod : reader.GetInt32(0)] =
                    (reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt32(2));
            }
        }

        var hashes = new Dictionary<int, string>();
        await using (var command = Command(connection, transaction, $"""
            SELECT x.pk, x.h
              FROM (SELECT {key} AS pk,
                           HASHBYTES('SHA2_256',
                               (SELECT {json} FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)) AS h
                      FROM {from} AS t) AS x
             ORDER BY x.pk, x.h;
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            IncrementalHash? current = null;
            var currentKey = NoPeriod;
            var first = true;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var pk = reader.IsDBNull(0) ? NoPeriod : reader.GetInt32(0);
                if (first || pk != currentKey)
                {
                    if (current is not null)
                    {
                        hashes[currentKey] = Convert.ToHexString(current.GetHashAndReset());
                        current.Dispose();
                    }

                    current = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    currentKey = pk;
                    first = false;
                }

                current!.AppendData((byte[])reader.GetValue(1));
            }

            if (current is not null)
            {
                hashes[currentKey] = Convert.ToHexString(current.GetHashAndReset());
                current.Dispose();
            }
        }

        if (counts.Count != hashes.Count || counts.Keys.Any(k => !hashes.ContainsKey(k)))
        {
            throw new InvalidOperationException($"Відбиток архіву: {table} — групи COUNT і SHA-256 не збіглися (рядки змінювались під час знімка?).");
        }

        return counts
            .OrderBy(c => c.Key)
            .Select(c => new ArchiveFingerprintBucket(
                table, c.Key == NoPeriod ? null : c.Key, c.Value.Count, c.Value.Checksum, hashes[c.Key]))
            .ToList();
    }

    /// <summary>Вираз колонки для <c>FOR JSON</c>; перетворення й «невидимість» для <c>BINARY_CHECKSUM</c> — у застереження.</summary>
    private static string JsonExpression(string table, Column column, List<string> notes)
    {
        var name = $"t.{Q(column.Name)}";
        string? converted = column.Type switch
        {
            "xml" or "text" or "ntext" => $"CONVERT(nvarchar(max), {name})",
            "image" => $"CONVERT(varbinary(max), {name})",
            "sql_variant" => $"CONCAT(CONVERT(nvarchar(128), SQL_VARIANT_PROPERTY({name}, 'BaseType')), N':', CONVERT(nvarchar(max), {name}))",
            _ when column.IsClr => $"{name}.ToString()",
            _ => null,
        };
        if (converted is null)
        {
            return name;
        }

        var checksumBlind = column.Type is "xml" or "text" or "ntext" or "image" or "geometry" or "geography"
            || (column.IsClr && column.Type is not "hierarchyid");
        notes.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"{table}.{column.Name} ({column.Type}): для FOR JSON перетворено{(checksumBlind ? "; BINARY_CHECKSUM колонку не бачить — лише SHA-256" : string.Empty)}"));
        return converted;
    }

    private static async Task<List<Column>> ColumnsAsync(
        SqlConnection connection, SqlTransaction? transaction, List<string> extra, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, """
            SELECT s.name + N'.' + t.name, c.name,
                   CASE WHEN ty.is_assembly_type = 1 THEN ty.name ELSE TYPE_NAME(c.system_type_id) END, ty.is_assembly_type
              FROM sys.tables t
              JOIN sys.schemas s ON s.schema_id = t.schema_id
              JOIN sys.columns c ON c.object_id = t.object_id
              JOIN sys.types ty ON ty.user_type_id = c.user_type_id
             WHERE s.name = N'arc' OR s.name + N'.' + t.name IN (SELECT value FROM STRING_SPLIT(@extra, N'|'))
             ORDER BY 1, c.column_id;
            """);
        command.Parameters.AddWithValue("@extra", string.Join("|", extra));
        var result = new List<Column>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new Column(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
        }

        return result;
    }

    private static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, string text)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        command.CommandTimeout = 600;
        return command;
    }

    private static string Quote(string table)
    {
        var dot = table.IndexOf('.', StringComparison.Ordinal);
        return $"{Q(table[..dot])}.{Q(table[(dot + 1)..])}";
    }

    private static string Q(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private sealed record Column(string Table, string Name, string Type, bool IsClr);
}
