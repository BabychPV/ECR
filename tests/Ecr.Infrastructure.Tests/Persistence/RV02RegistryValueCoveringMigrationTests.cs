using System.Globalization;
using System.Xml.Linq;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Configurations;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Міграція <c>RV02_RegistryValueCovering</c>: <c>UQ_RegistryValue</c> — ключ (<c>RegistryEntryId</c>,
/// <c>RegistryFieldDefId</c>), унікальний, у <c>INCLUDE</c> — усі інші колонки рядка, включно з колонками періоду.
/// </summary>
/// <remarks>
/// ⚠ Своя база, зупинена на міграції перед цією: так виглядає майданчик до оновлення. Перевіряється: форма до/після,
/// Down і повторний Up, ідемпотентний <c>migration.sql</c> двічі (другий — 0 змін), індекс, уже перебудований DBA, гілка
/// без <c>ONLINE</c> (редакція 4), і план: читання значень записів (як <c>ListValuesForEntriesAsync</c>) і знімок
/// <c>FOR SYSTEM_TIME AS OF</c> — без дочитування з <c>PK_RegistryValue</c>.
/// <para>
/// Мутація: прибрати <c>IncludeProperties</c>/INCLUDE у міграції — червоніють форма й план; прибрати перевірку
/// <c>@rv02Covering</c> — другий прогін скрипту перебудовує індекс (червоніє «0 змін» за <c>create_date</c>).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class RV02RegistryValueCoveringMigrationTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string ShowPlanNs = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>Остання міграція перед цією.</summary>
    private const string BeforeMigration = "20261218160419_D603CellWindowDaysBeforeEnd";

    private const string ThisMigration = "20261219094721_RV02_RegistryValueCovering";

    private const string Index = "UQ_RegistryValue";

    private static readonly string Covered = string.Join(',', RegistryValueConfiguration.RegistryValueCoveredColumns.Order(StringComparer.Ordinal));

    /// <summary>After the last migration: RG01 (F405) adds the version of the row, a column the model does not know.</summary>
    private static readonly string Latest = string.Join(
        ',', RegistryValueConfiguration.RegistryValueCoveredColumns.Append("RowVer").Order(StringComparer.Ordinal));

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Індекс_на_базі_останньої_міграції_покриває_рядок()
    {
        await AssertShapeAsync(sql.ConnectionString, Latest);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Up_Down_Up_перебудовує_індекс_в_обидва_боки()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;

        await AssertShapeAsync(cs, included: string.Empty);

        await MigrateAsync(cs, ThisMigration);
        await AssertShapeAsync(cs, Covered);

        await MigrateAsync(cs, BeforeMigration);
        await AssertShapeAsync(cs, included: string.Empty);

        await MigrateAsync(cs, ThisMigration);
        await AssertShapeAsync(cs, Covered);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Ідемпотентний_скрипт_двічі_другий_прогін_нічого_не_змінює()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;

        await RunIdempotentScriptAsync(cs);
        await AssertShapeAsync(cs, Latest);
        var built = await IndexStampAsync(cs);

        await RunIdempotentScriptAsync(cs);
        await AssertShapeAsync(cs, Latest);
        Assert.Equal(1, await ScalarAsync<int>(
            cs, $"SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'{ThisMigration}'"));

        // Та сама команда ще раз напряму (перезапуск після збою посередині): індекс не перебудовується.
        await ExecuteAsync(cs, RV02_RegistryValueCovering.CoveringIndexSql(D450DocumentOwnerIndex.EngineEditionExpression));
        await AssertShapeAsync(cs, Latest);
        Assert.Equal(built, await IndexStampAsync(cs));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Гілка_без_ONLINE_будує_ту_саму_форму_і_відкочується()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;

        var offline = RV02_RegistryValueCovering.CoveringIndexSql("4");
        Assert.Contains("DECLARE @rv02Edition int = 4;", offline, StringComparison.Ordinal);
        Assert.Contains("ONLINE = ON", RV02_RegistryValueCovering.CoveringIndexSql(D450DocumentOwnerIndex.EngineEditionExpression), StringComparison.Ordinal);

        await ExecuteAsync(cs, offline);
        await AssertShapeAsync(cs, Covered);

        await ExecuteAsync(cs, RV02_RegistryValueCovering.KeyOnlyIndexSql("4"));
        await AssertShapeAsync(cs, included: string.Empty);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Читання_значень_записів_і_знімок_AS_OF_без_дочитування_з_кластерного()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        await MigrateAsync(cs, ThisMigration);
        var (defId, entryIds) = await SeedAsync(cs);

        var ids = string.Join(',', entryIds.Take(20));
        var entity = await PlanAsync(cs, $"""
            SELECT [r].[Id], [r].[ChangedByUserId], [r].[PeriodEnd], [r].[PeriodStart], [r].[RegistryEntryId],
                   [r].[RegistryFieldDefId], [r].[ValueBool], [r].[ValueDate], [r].[ValueNumeric], [r].[ValueRefEntryId],
                   [r].[ValueString], [r].[ValueUnitId]
              FROM [dic].[RegistryValue] AS [r] WHERE [r].[RegistryEntryId] IN ({ids}) ORDER BY [r].[Id] OPTION (RECOMPILE);
            """);
        var snapshot = await PlanAsync(cs, $"""
            DECLARE @at datetime2 = SYSUTCDATETIME();
            SELECT [r0].[RegistryEntryId], [r0].[RegistryFieldDefId], [r0].[ValueNumeric], [r0].[ValueString],
                   [r0].[ValueDate], [r0].[ValueBool], [r0].[ValueRefEntryId], [r0].[ValueUnitId]
              FROM [dic].[RegistryEntry] FOR SYSTEM_TIME AS OF @at AS [r]
              JOIN [dic].[RegistryValue] FOR SYSTEM_TIME AS OF @at AS [r0] ON [r].[Id] = [r0].[RegistryEntryId]
             WHERE [r].[RegistryDefId] = {defId} OPTION (RECOMPILE);
            """);

        output.WriteLine($"entity: {string.Join("; ", entity)}");
        output.WriteLine($"snapshot: {string.Join("; ", snapshot)}");
        Assert.Contains(entity, op => op.EndsWith($"[{Index}]", StringComparison.Ordinal));
        Assert.DoesNotContain(entity, op => op.EndsWith("[PK_RegistryValue]", StringComparison.Ordinal));
        Assert.Contains(snapshot, op => op.EndsWith($"[{Index}]", StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot, op => op.EndsWith("[PK_RegistryValue]", StringComparison.Ordinal));
    }

    /// <summary>Форма за каталогом: унікальний, ключ (запис, поле), INCLUDE — <paramref name="included"/> (за алфавітом).</summary>
    private static async Task AssertShapeAsync(string cs, string included)
    {
        Assert.Equal(1, await ScalarAsync<int>(
            cs, $"SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dic.RegistryValue') AND name = N'{Index}' AND is_unique = 1"));
        Assert.Equal("RegistryEntryId,RegistryFieldDefId", await ColumnsAsync(cs, includedColumns: false, "ic.key_ordinal"));
        Assert.Equal(included, await ColumnsAsync(cs, includedColumns: true, "c.name") ?? string.Empty);
    }

    private static Task<string> ColumnsAsync(string cs, bool includedColumns, string order)
        => ScalarAsync<string>(
            cs,
            $"""
            SELECT STRING_AGG(CAST(c.name AS nvarchar(max)), N',') WITHIN GROUP (ORDER BY {order})
              FROM sys.indexes AS i
              JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
              JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
             WHERE i.object_id = OBJECT_ID(N'dic.RegistryValue') AND i.name = N'{Index}'
               AND ic.is_included_column = {(includedColumns ? 1 : 0)};
            """);

    /// <summary>Мітка побудови індексу: перебудова міняє <c>STATS_DATE</c> статистики індексу.</summary>
    private static Task<string> IndexStampAsync(string cs)
        => ScalarAsync<string>(
            cs,
            $"""
            SELECT CONCAT(CONVERT(nvarchar(40), STATS_DATE(i.object_id, i.index_id), 126), N'#', p.partition_id)
              FROM sys.indexes AS i JOIN sys.partitions AS p ON p.object_id = i.object_id AND p.index_id = i.index_id
             WHERE i.object_id = OBJECT_ID(N'dic.RegistryValue') AND i.name = N'{Index}';
            """);

    /// <summary>Фактичний план: «оператор → [індекс]» по всіх доступах до <c>dic.RegistryValue</c>.</summary>
    private static async Task<List<string>> PlanAsync(string cs, string query)
    {
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "UPDATE STATISTICS dic.RegistryValue; UPDATE STATISTICS dic.RegistryEntry; SET STATISTICS XML ON;";
            await setup.ExecuteNonQueryAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var found = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount != 1 || reader.GetFieldType(0) != typeof(string)
                    || !reader.GetString(0).Contains("ShowPlanXML", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var rel in XDocument.Parse(reader.GetString(0)).Descendants(XName.Get("RelOp", ShowPlanNs)))
                {
                    foreach (var target in rel.Elements().SelectMany(e => e.Elements(XName.Get("Object", ShowPlanNs))))
                    {
                        if ((string?)target.Attribute("Table") == "[RegistryValue]")
                        {
                            found.Add($"{(string?)rel.Attribute("PhysicalOp")} {(string?)target.Attribute("Index")}");
                        }
                    }
                }
            }
        }
        while (await reader.NextResultAsync());

        return found;
    }

    /// <summary>
    /// Довідник на 1000 записів × 20 полів: опис і записи — сутностями (штатна модель), поля й значення — SQL, як
    /// <c>RegistryValueRefIndexTests</c>. База своя, тож прибирання не потрібне.
    /// </summary>
    private static async Task<(int DefId, List<long> EntryIds)> SeedAsync(string cs)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = new TestDocumentBuilder(cs).CreateContext();

        var def = new RegistryDef(EcrCode.Create($"RV{tag}"), Name($"RV02 {tag}"), isTemporal: false);
        db.RegistryDefs.Add(def);
        await db.SaveChangesAsync();

        var entries = Enumerable.Range(0, 1000)
            .Select(i => new RegistryEntry(def.Id, EcrCode.Create($"E{tag}{i:D4}"), Name($"E{i}")))
            .ToList();
        db.RegistryEntries.AddRange(entries);
        await db.SaveChangesAsync();

        const string fieldName = """{"en":"F"}""";
        // ⚠ The fields by SQL of the older scheme: the model of today would insert SystemRole, a column of a later migration (FR01).
        await ExecuteAsync(cs, $"""
            INSERT cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal)
            SELECT {def.Id}, CONCAT(N'F{tag}', FORMAT(n.[value], '00')), N'{fieldName}', {(byte)CellDataType.Decimal}, n.[value]
              FROM STRING_SPLIT(N'{string.Join(',', Enumerable.Range(0, 20))}', N',') AS s
             CROSS APPLY (SELECT CAST(s.[value] AS int) AS [value]) AS n;

            INSERT dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueNumeric)
            SELECT e.Id, f.Id, e.Id + f.Id
              FROM dic.RegistryEntry AS e CROSS JOIN cfg.RegistryFieldDef AS f
             WHERE e.RegistryDefId = {def.Id} AND f.RegistryDefId = {def.Id};
            """);

        return (def.Id, [.. entries.Select(e => (long)e.Id).Order()]);
    }

    private static LocalizedText Name(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Своя база (з видаленням у кінці), зупинена на міграції перед цією.</summary>
    private async Task<OwnDatabase> OwnDatabaseBeforeMigrationAsync()
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + "_RV02" + Guid.NewGuid().ToString("N")[..6];

        await ExecuteAsync(
            new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString,
            $"CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE Latin1_General_100_CI_AS_SC;");

        builder.InitialCatalog = name;
        var database = new OwnDatabase(builder.ConnectionString, name, sql.ConnectionString);
        await MigrateAsync(database.ConnectionString, BeforeMigration);

        return database;
    }

    /// <summary>Своя база тесту; <c>DisposeAsync</c> її знищує.</summary>
    private sealed class OwnDatabase(string connectionString, string name, string serverConnectionString) : IAsyncDisposable
    {
        public string ConnectionString { get; } = connectionString;

        public async ValueTask DisposeAsync()
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync(
                new SqlConnectionStringBuilder(serverConnectionString) { InitialCatalog = "master" }.ConnectionString,
                $"""
                IF DB_ID(N'{name}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{name}];
                END
                """);
        }
    }

    /// <summary>Той самий <c>migration.sql</c> (<c>--idempotent</c>), що в розгортанні, пакетами по <c>GO</c>.</summary>
    private static async Task RunIdempotentScriptAsync(string connectionString)
    {
        string script;
        await using (var db = CreateContext(connectionString))
        {
            script = MigratedDatabaseCache.IdempotentScript(db);
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var batch in SqlBatches.Split(script))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            command.CommandTimeout = 300;
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task MigrateAsync(string connectionString, string? target = null)
    {
        await using var db = CreateContext(connectionString);
        await MigratedDatabaseCache.MigrateAsync(db, target);
    }

    private static EcrDbContext CreateContext(string connectionString)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);

    private static async Task ExecuteAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string query)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        var result = await command.ExecuteScalarAsync();

        if (result is null or DBNull)
        {
            return default!;
        }

        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(result, target, CultureInfo.InvariantCulture);
    }
}
