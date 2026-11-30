// tests/Ecr.Infrastructure.Tests/Persistence/CalculationSubstanceIndexTests.cs
using System.Data.Common;
using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>Окрема база: тест знімає й будує індекси таблиць <c>calc.*</c>.</summary>
public sealed class SubstanceIndexDatabase : IAsyncLifetime
{
    private readonly SqlServerFixture database = SqlServerFixture.WithOwnDatabase("_subix");

    /// <summary>Рядок підключення до окремої бази.</summary>
    public string ConnectionString => database.ConnectionString;

    /// <inheritdoc />
    public async Task InitializeAsync() => await database.InitializeAsync();

    /// <inheritdoc />
    public async Task DisposeAsync() => await database.DisposeAsync();
}

/// <summary>
/// calc-speedup-2 AC-3: фільтровані індекси за речовиною на <c>calc.CalculationResult/Step</c>
/// (<c>07-partition-tables.sql</c>) і те, що запит сканера посилань видалення довідника може ними скористатись.
/// </summary>
/// <remarks>
/// Мутації: не будувати індекс або будувати без фільтра — червоний перший тест (без індексу — і другий). Другий тест —
/// запит сканера з підказкою індексу: якби умова запиту не покривала фільтр, SQL Server відмовив би (помилка 8622).
/// </remarks>
public sealed class CalculationSubstanceIndexTests(SubstanceIndexDatabase database) : IClassFixture<SubstanceIndexDatabase>
{
    private static readonly (string Table, string Index)[] Indexes =
    [
        ("calc.CalculationResult", "IX_CalculationResult_Substance"),
        ("calc.CalculationStep", "IX_CalculationStep_Substance"),
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Індекси_є_на_новій_базі_будуються_на_наявній_і_повтор_нічого_не_перебудовує()
    {
        foreach (var (table, index) in Indexes)
        {
            Assert.Equal(Shape, await ShapeAsync(table, index));
            await ExecuteAsync($"DROP INDEX {index} ON {table};");
        }

        await RunScript07Async();
        foreach (var (table, index) in Indexes)
        {
            Assert.Equal(Shape, await ShapeAsync(table, index));
        }

        var identity = await IdentityAsync();
        await RunScript07Async();
        Assert.Equal(identity, await IdentityAsync());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Запит_сканера_посилань_може_взяти_фільтрований_індекс()
    {
        var capture = new CaptureSql();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(database.ConnectionString).AddInterceptors(capture).Options);
        var registry = new RegistryDef(
            EcrCode.Create("CS2_SUBSTANCE_IX"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Index" }), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        Assert.NotNull(await new RegistryDeletionStore(db).ReadFactsAsync(registry.Code, lockForChange: false, CancellationToken.None));

        foreach (var (table, index) in Indexes)
        {
            var from = $"FROM [{table.Replace(".", "].[", StringComparison.Ordinal)}] AS r";
            var text = Assert.Single(
                capture.Commands,
                c => c.Contains(from, StringComparison.Ordinal) && c.Contains("[SubstanceEntryId]", StringComparison.Ordinal));
            var forced = text.Replace(from, $"{from} WITH (INDEX({index}))", StringComparison.Ordinal);
            await ExecuteAsync($"DECLARE @id int = {registry.Id.ToString(CultureInfo.InvariantCulture)}; {forced}");
        }
    }

    private const string Shape = "SubstanceEntryId|([SubstanceEntryId] IS NOT NULL)|ps_ByPeriodKey|PAGE";

    private Task<string> ShapeAsync(string table, string index) => ScalarAsync($"""
        SELECT CONCAT(
            (SELECT STRING_AGG(c.name COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
               FROM sys.index_columns AS ic
               JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0),
            '|', i.filter_definition COLLATE DATABASE_DEFAULT, '|', ds.name COLLATE DATABASE_DEFAULT, '|',
            (SELECT MIN(p.data_compression_desc COLLATE DATABASE_DEFAULT) FROM sys.partitions AS p
              WHERE p.object_id = i.object_id AND p.index_id = i.index_id))
        FROM sys.indexes AS i JOIN sys.data_spaces AS ds ON ds.data_space_id = i.data_space_id
        WHERE i.object_id = OBJECT_ID(N'{table}') AND i.name = N'{index}';
        """);

    private Task<string> IdentityAsync() => ScalarAsync("""
        SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(i.name, ':', p.partition_number, ':', p.hobt_id)), ',')
               WITHIN GROUP (ORDER BY i.name, p.partition_number)
          FROM sys.indexes AS i JOIN sys.partitions AS p ON p.object_id = i.object_id AND p.index_id = i.index_id
         WHERE i.name IN (N'IX_CalculationResult_Substance', N'IX_CalculationStep_Substance');
        """);

    private async Task RunScript07Async()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", "07-partition-tables.sql");
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        foreach (var batch in SqlBatches.Split(await File.ReadAllTextAsync(path)))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            command.CommandTimeout = 300;
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private sealed class CaptureSql : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
