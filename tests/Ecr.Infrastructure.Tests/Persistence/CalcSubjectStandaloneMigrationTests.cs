// tests/Ecr.Infrastructure.Tests/Persistence/CalcSubjectStandaloneMigrationTests.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ integ-calc-subject (L1-1, AC-5): міграція <c>CalcSubjectStandalone</c> на НАЯВНІЙ базі — шляхом розгортання
/// (ідемпотентний скрипт двічі): документні прогони й результати зберігають <c>ProjectId</c>/<c>DocumentId</c>, колонки стають
/// NULL-допустимими без перебудови індексів (індекс 07-partition-tables.sql з <c>DocumentId</c> не заважає), CHECK власника
/// відхиляє рядок без власника. ✎ fx-calc-subject-followups: те саме для <c>CalcSubjectIssues</c> (AC-7) і CHECK власника
/// <c>WITH NOCHECK</c> з окремою перевіркою довіри (AC-5).
/// </summary>
[Collection("SqlServer")]
public sealed class CalcSubjectStandaloneMigrationTests(SqlServerFixture sql)
{
    private const string Before = "20261205091205_RDS02PermitFactShape";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Upgrade_keeps_document_results_and_requires_exactly_one_owner()
    {
        var connectionString = await CreateDatabaseBeforeAsync();
        try
        {
            // Наявні дані до оновлення: проєкт, прогін, документний результат; індекс зі скрипта 07 на DocumentId.
            await ExecAsync(connectionString, """
                CREATE NONCLUSTERED INDEX IX_CalculationResult_DocRun_Test
                    ON calc.CalculationResult (PeriodKey, DocumentId, CalculationRunId) INCLUDE (Value);
                """);
            var (runId, resultId, issueId) = await SeedDocumentResultAsync(connectionString);

            await RunIdempotentScriptAsync(connectionString);
            await RunIdempotentScriptAsync(connectionString);

            Assert.Equal(1, await ScalarAsync<int>(connectionString,
                "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId LIKE N'%[_]CalcSubjectStandalone'"));
            Assert.Equal(424242L, await ScalarAsync<long>(connectionString,
                $"SELECT DocumentId FROM calc.CalculationResult WHERE Id = {resultId}"));
            Assert.Equal(1, await ScalarAsync<int>(connectionString,
                $"SELECT CASE WHEN ProjectId IS NOT NULL AND CalcSubjectId IS NULL THEN 1 ELSE 0 END FROM calc.CalculationRun WHERE Id = {runId}"));
            Assert.True(await ScalarAsync<bool>(connectionString,
                "SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID(N'calc.CalculationResult') AND name = N'DocumentId'"));

            // Без власника — 547 (CK_CRes_Owner, CK_CalculationRun_Owner).
            Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecAsync(connectionString,
                $"UPDATE calc.CalculationResult SET DocumentId = NULL WHERE Id = {resultId}"))).Number);
            Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecAsync(connectionString,
                $"UPDATE calc.CalculationRun SET ProjectId = NULL WHERE Id = {runId}"))).Number);

            // ✎ fx-calc-subject-followups AC-7: документна проблема пережила оновлення; проблема без власника чи з двома — 547.
            Assert.Equal(1, await ScalarAsync<int>(connectionString,
                $"SELECT COUNT(*) FROM calc.CalculationIssue WHERE Id = {issueId} AND DocumentId = 424242 AND TableDefId = 777004 AND CalcSubjectId IS NULL"));
            Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecAsync(connectionString,
                $"UPDATE calc.CalculationIssue SET DocumentId = NULL, TableDefId = NULL WHERE Id = {issueId}"))).Number);
            Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecAsync(connectionString,
                $"UPDATE calc.CalculationIssue SET CalcSubjectId = 1 WHERE Id = {issueId}"))).Number);

            // ✎ AC-5: CHECK власника — WITH NOCHECK (без скану в вікні); окрема перевірка поза вікном повертає довіру на тих самих
            // даних, тобто наявні рядки його задовольняють.
            const string Untrusted = "SELECT COUNT(*) FROM sys.check_constraints WHERE name IN (N'CK_CRes_Owner', N'CK_CIssue_Owner') AND is_not_trusted = 1";
            Assert.Equal(2, await ScalarAsync<int>(connectionString, Untrusted));
            await ExecAsync(connectionString, Ecr.Infrastructure.Persistence.Migrations.CalcSubjectIssues.ValidateOwnerConstraintsSql);
            Assert.Equal(0, await ScalarAsync<int>(connectionString, Untrusted));
            Assert.Equal(1, await ScalarAsync<int>(connectionString,
                "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'calc.CalculationResult') AND name = N'IX_CalculationResult_Subject' AND has_filter = 1"));
        }
        finally
        {
            await DropAsync(connectionString);
        }
    }

    /// <summary>
    /// Документний прогін і результат «як на наявній базі». Батьківські рядки (проєкт, версія, одиниця) тест не будує: FK на
    /// мить вимкнено, потім увімкнено без перевірки наявних рядків — міграція їх не перевіряє, а предмет тесту — колонки.
    /// </summary>
    private static async Task<(long RunId, long ResultId, long IssueId)> SeedDocumentResultAsync(string connectionString)
    {
        await ExecAsync(connectionString, """
            ALTER TABLE calc.CalculationRun NOCHECK CONSTRAINT ALL;
            ALTER TABLE calc.CalculationResult NOCHECK CONSTRAINT ALL;
            ALTER TABLE calc.CalculationIssue NOCHECK CONSTRAINT ALL;
            """);
        var runId = await ScalarAsync<long>(connectionString, """
            INSERT calc.CalculationRun (ProjectId, PeriodKey, Status, StartedAt)
            OUTPUT INSERTED.Id VALUES (777001, 209801, N'Current', SYSUTCDATETIME());
            """);
        var resultId = await ScalarAsync<long>(connectionString, $"""
            DECLARE @id bigint = NEXT VALUE FOR calc.CalculationResultSeq;
            INSERT calc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, OutputCode, Value, UnitId)
            VALUES (209801, @id, {runId}, 777002, 424242, N'Y', 1.5, 777003);
            SELECT @id;
            """);
        var issueId = await ScalarAsync<long>(connectionString, $"""
            INSERT calc.CalculationIssue (DocumentId, PeriodKey, TableDefId, RowKey, RowNumber, Kind, CalculationRunId, DetectedAt)
            OUTPUT INSERTED.Id VALUES (424242, 209801, 777004, N'R1', 1, N'NoMatchingRule', {runId}, SYSUTCDATETIME());
            """);
        await ExecAsync(connectionString, """
            ALTER TABLE calc.CalculationRun CHECK CONSTRAINT ALL;
            ALTER TABLE calc.CalculationResult CHECK CONSTRAINT ALL;
            ALTER TABLE calc.CalculationIssue CHECK CONSTRAINT ALL;
            """);
        return (runId, resultId, issueId);
    }

    private async Task<string> CreateDatabaseBeforeAsync()
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + "_CALCSUBJ";
        await ExecAsync(
            new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString,
            $"""
            IF DB_ID(N'{name}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{name}];
            END
            CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE Latin1_General_100_CI_AS_SC;
            """);

        builder.InitialCatalog = name;
        await using var db = CreateContext(builder.ConnectionString);
        await db.GetService<IMigrator>().MigrateAsync(Before);
        return builder.ConnectionString;
    }

    private static async Task DropAsync(string connectionString)
    {
        var name = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        SqlConnection.ClearAllPools();
        await ExecAsync(
            new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master", Pooling = false }.ConnectionString,
            $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END");
    }

    /// <summary>Той самий <c>migration.sql</c>, що виконує розгортання (<c>--idempotent</c>), пакетами <c>GO</c>.</summary>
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

    private static EcrDbContext CreateContext(string connectionString)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo")).Options);

    private static async Task ExecAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
