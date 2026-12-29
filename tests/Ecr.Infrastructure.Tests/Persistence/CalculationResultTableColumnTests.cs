// tests/Ecr.Infrastructure.Tests/Persistence/CalculationResultTableColumnTests.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// D-401: <c>TableInstanceId bigint NULL</c> у <c>calc.CalculationResult/Input/Step</c>; ключ
/// <c>IX_CalculationResult_DocRun</c> — <c>(DocumentId, PeriodKey, CalculationRunId, Kind, TableInstanceId)</c> на
/// <c>ps_ByPeriodKey</c>; перебудова індексу на наявній базі (до D-401, з INCLUDE D-401, з ключем CRY01) ідемпотентна.
/// </summary>
/// <remarks>
/// ⛔ Мутаційний доказ: повернути <c>TableInstanceId</c> в INCLUDE у <c>07-partition-tables.sql</c> (обидва місця) —
/// червоніє <see cref="DocRun_веде_Kind_і_TableInstanceId_у_ключі_на_схемі_партиціонування"/>; прибрати блок
/// «CRY01 … для наявних баз» або умову на <c>DocumentId</c> у ньому — червоніє <see cref="An_upgraded_index_has_the_new_key_and_a_second_run_changes_nothing"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalculationResultTableColumnTests(SqlServerFixture sql)
{
    private const string DocRun = "IX_CalculationResult_DocRun";

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("calc.CalculationResult")]
    [InlineData("calc.CalculationInput")]
    [InlineData("calc.CalculationStep")]
    public async Task Колонка_TableInstanceId_є_bigint_NULL_без_значення_за_замовчуванням(string table)
    {
        var column = await ScalarAsync($"""
            SELECT CONCAT(TYPE_NAME(c.user_type_id), '|', c.is_nullable, '|', ISNULL(CAST(c.default_object_id AS varchar(20)), ''))
            FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'{table}') AND c.name = N'TableInstanceId';
            """);

        Assert.Equal("bigint|1|0", column);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task DocRun_веде_Kind_і_TableInstanceId_у_ключі_на_схемі_партиціонування()
    {
        Assert.Equal(CurrentShape, await DocRunStateAsync());
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("PeriodKey, DocumentId, CalculationRunId", "SourceRowKey, Value, UnitId, SubstanceEntryId")]
    [InlineData("PeriodKey, DocumentId, CalculationRunId", "SourceRowKey, Value, UnitId, SubstanceEntryId, TableInstanceId")]
    [InlineData("PeriodKey, DocumentId, CalculationRunId, Kind, TableInstanceId", "SourceRowKey, Value, UnitId, SubstanceEntryId")]
    public async Task An_upgraded_index_has_the_new_key_and_a_second_run_changes_nothing(string oldKey, string includeTail)
    {
        var (create, rebuild) = ReadIndexBatches();

        try
        {
            // Стара база: до D-401 (без TableInstanceId), D-401 (TableInstanceId в INCLUDE) або CRY01 (місяць перший), на тій самій схемі.
            await ExecuteAsync($"""
                CREATE NONCLUSTERED INDEX {DocRun}
                    ON calc.CalculationResult ({oldKey})
                    INCLUDE (MethodologyVersionId, OutputCode, {includeTail})
                    WITH (DROP_EXISTING = ON) ON ps_ByPeriodKey (PeriodKey);
                """);
            Assert.NotEqual(CurrentShape, await DocRunStateAsync());

            await ExecuteAsync(create);
            await ExecuteAsync(rebuild);
            Assert.Equal(CurrentShape, await DocRunStateAsync());

            // The second deployment: the key is there, so nothing is built again.
            var before = await ScalarAsync(IndexIdentityQuery);
            await ExecuteAsync(create);
            await ExecuteAsync(rebuild);
            Assert.Equal(CurrentShape, await DocRunStateAsync());
            Assert.Equal(before, await ScalarAsync(IndexIdentityQuery));
        }
        finally
        {
            await ExecuteAsync(rebuild);
        }
    }

    /// <summary>The way back (runbook 9.1) takes the index away; a script that finds none builds it whole, and its own rebuild has nothing to do.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_index_taken_away_is_built_whole_by_the_next_deployment()
    {
        var (create, rebuild) = ReadIndexBatches();
        try
        {
            await ExecuteAsync($"DROP INDEX IF EXISTS {DocRun} ON calc.CalculationResult;");
            await ExecuteAsync(create);
            Assert.Equal(CurrentShape, await DocRunStateAsync());

            var before = await ScalarAsync(IndexIdentityQuery);
            await ExecuteAsync(rebuild);
            Assert.Equal(before, await ScalarAsync(IndexIdentityQuery));
        }
        finally
        {
            await ExecuteAsync(create);
        }
    }

    /// <summary>Форма: ключ за порядком | INCLUDE за порядком | схема розміщення.</summary>
    private const string CurrentShape =
        "DocumentId,PeriodKey,CalculationRunId,Kind,TableInstanceId"
        + "|MethodologyVersionId,OutputCode,SourceRowKey,Value,UnitId,SubstanceEntryId"
        + "|ps_ByPeriodKey";

    // Ідентичність індексу: кількість рядків sys.partitions і найбільший partition_id (перебудова створює нові).
    private const string IndexIdentityQuery = $"""
        SELECT CONCAT(COUNT(*), '|', MAX(p.hobt_id))
        FROM sys.partitions AS p JOIN sys.indexes AS i ON i.object_id = p.object_id AND i.index_id = p.index_id
        WHERE i.object_id = OBJECT_ID(N'calc.CalculationResult') AND i.name = N'{DocRun}';
        """;

    /// <summary>The two batches of the script that deal with the index, in their order: made when missing, rebuilt when its key is another.</summary>
    private static (string Create, string Rebuild) ReadIndexBatches()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", "07-partition-tables.sql");
        var batches = SqlBatches.Split(File.ReadAllText(path))
            .Where(b => b.Contains($"CREATE NONCLUSTERED INDEX {DocRun}", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, batches.Count);
        Assert.DoesNotContain("DROP_EXISTING = ON", batches[0], StringComparison.Ordinal);
        Assert.Contains("DROP_EXISTING = ON", batches[1], StringComparison.Ordinal);
        return (batches[0], batches[1]);
    }

    private Task<string> DocRunStateAsync() => ScalarAsync($"""
        SELECT CONCAT(
            (SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns AS ic
               JOIN sys.indexes AS i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
               JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE i.object_id = OBJECT_ID(N'calc.CalculationResult') AND i.name = N'{DocRun}'
                AND ic.is_included_column = 0),
            '|',
            (SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.index_column_id) FROM sys.index_columns AS ic
               JOIN sys.indexes AS i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
               JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE i.object_id = OBJECT_ID(N'calc.CalculationResult') AND i.name = N'{DocRun}'
                AND ic.is_included_column = 1),
            '|',
            (SELECT ds.name FROM sys.indexes AS i JOIN sys.data_spaces AS ds ON ds.data_space_id = i.data_space_id
              WHERE i.object_id = OBJECT_ID(N'calc.CalculationResult') AND i.name = N'{DocRun}'));
        """);

    private async Task<string> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(true);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return Convert.ToString(await command.ExecuteScalarAsync().ConfigureAwait(true), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(true);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync().ConfigureAwait(true);
    }
}
