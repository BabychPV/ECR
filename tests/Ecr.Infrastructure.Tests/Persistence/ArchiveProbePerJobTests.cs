// tests/Ecr.Infrastructure.Tests/Persistence/ArchiveProbePerJobTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 6): проба архіву в задачі перерахунку — один <c>EXISTS</c> на період за задачу, і лише
/// архівний період дає «так»; поза задачею — «так» без запиту (кожна проба питає архів сама, як було).
/// </summary>
/// <remarks>МУТАЦІЯ: <c>MayHaveArchivedAsync</c> завжди <c>true</c> — червоний (порожній період у задачі).</remarks>
[Collection("SqlServer")]
public sealed class ArchiveProbePerJobTests(SqlServerFixture sql)
{
    private const int ArchivedPeriod = 209712;
    private const int EmptyPeriod = 209711;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "CALC-ENGINE-PERF-6")]
    public async Task У_задачі_архів_питають_раз_на_період_і_лише_архівний_каже_так()
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        await ExecAsync($"""
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            VALUES ({ArchivedPeriod}, {rowId}, {instanceId}, N'A', NULL, 1, 0, '2020-01-01');
            """);
        try
        {
            await using var db = sql.CreateContext();
            var reader = new ArchiveAwareCellReader(db);

            // Поза задачею — «так» без запиту (як було).
            Assert.True(await reader.MayHaveArchivedAsync(new PeriodKey(EmptyPeriod), CancellationToken.None));

            using (CalculationJobCache.Begin())
            {
                Assert.True(await reader.MayHaveArchivedAsync(new PeriodKey(ArchivedPeriod), CancellationToken.None));
                Assert.False(await reader.MayHaveArchivedAsync(new PeriodKey(EmptyPeriod), CancellationToken.None));

                // Відповідь кешована на задачу: архівний рядок зник — у цій задачі відповідь та сама (один запит на період).
                await ExecAsync($"DELETE FROM arc.TableRow WHERE PeriodKey = {ArchivedPeriod} AND Id = {rowId};");
                Assert.True(await reader.MayHaveArchivedAsync(new PeriodKey(ArchivedPeriod), CancellationToken.None));
            }

            using (CalculationJobCache.Begin())
            {
                Assert.False(await reader.MayHaveArchivedAsync(new PeriodKey(ArchivedPeriod), CancellationToken.None));
            }
        }
        finally
        {
            await ExecAsync($"DELETE FROM arc.TableRow WHERE PeriodKey = {ArchivedPeriod} AND Id = {rowId};");
        }
    }

    private async Task ExecAsync(string sqlText)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sqlText;
        await command.ExecuteNonQueryAsync();
    }
}
