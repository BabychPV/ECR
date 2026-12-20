// tests/Ecr.Infrastructure.Tests/Jobs/DataIntegrityWorld.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Own project, document, methodology version and helpers for the integrity invariant tests. Every check is scoped to the
/// world's project: the test database is shared, other tests' rows must not decide these assertions.
/// </summary>
internal sealed class DataIntegrityWorld
{
    private DataIntegrityWorld(SqlServerFixture sql, TestDocumentBuilder builder, TestDocument doc)
    {
        Sql = sql;
        Builder = builder;
        Doc = doc;
    }

    public SqlServerFixture Sql { get; }

    public TestDocumentBuilder Builder { get; }

    public TestDocument Doc { get; }

    public int Period => Doc.PeriodKey.Value;

    public IReadOnlyList<string> RowKeys { get; private set; } = [];

    public int VersionId { get; private set; }

    public int UnitId { get; private set; }

    public static async Task<DataIntegrityWorld> ArrangeAsync(SqlServerFixture sql, int periodKey = 202601, int rowCount = 3)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: periodKey, rowCount: rowCount);
        var world = new DataIntegrityWorld(sql, builder, doc);

        await using var db = builder.CreateContext();
        world.RowKeys = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.TableInstanceId == doc.TableInstanceId)
            .OrderBy(r => r.Ordinal)
            .Select(r => r.RowKeyValue)
            .ToListAsync();
        world.UnitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

        var code = $"DII_{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        var methodology = new Methodology(EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "V1", CalculationLevel.Configuration, createdByUserId: 1, DateTime.UtcNow);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        world.VersionId = version.Id;
        return world;
    }

    /// <summary>A run of this project; <paramref name="current"/> - finished and current (written directly, as a past run).</summary>
    public async Task<long> RunAsync(long? documentId, int? period, DateTime startedAt, bool current = false)
    {
        await using var db = Builder.CreateContext();
        var run = new CalculationRun(Doc.ProjectId, period, triggeredByUserId: null, startedAt, documentId);
        if (current)
        {
            run.Complete("Succeeded", startedAt.AddMinutes(1), "{}", errorMessage: null);
            run.MakeCurrent();
        }

        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    /// <summary>One result row, the way the bulk writer stores it (id from the shared sequence).</summary>
    public async Task<long> ResultAsync(
        long runId, string rowKey, long? documentId = null, int? period = null, long? instanceId = null, string output = "OUT_A",
        decimal value = 1m)
        => (long)(await ScalarAsync($"""
            DECLARE @id bigint = NEXT VALUE FOR calc.CalculationResultSeq;
            INSERT calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            VALUES (@id, {runId}, {VersionId}, {period ?? Period}, {documentId ?? Doc.DocumentId}, N'{rowKey}', N'{output}',
                    {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {UnitId}, {instanceId ?? Doc.TableInstanceId});
            SELECT @id;
            """))!;

    /// <summary>Rows of every key of the main instance for one run (a full calculation of the period).</summary>
    public async Task FullResultsAsync(long runId, long? documentId = null, int? period = null, long? instanceId = null, IReadOnlyList<string>? keys = null)
    {
        foreach (var key in keys ?? RowKeys)
        {
            await ResultAsync(runId, key, documentId, period, instanceId);
        }
    }

    /// <summary>Completes the run through the product path (switch transaction of <see cref="RunCalculationHandler"/>).</summary>
    public async Task<Exception?> CompleteAsync(long runId, DateTime utcNow)
    {
        try
        {
            await using var db = Sql.CreateContext();
            var clock = new TestClock(utcNow);
            var handler = new RunCalculationHandler(
                Substitute.For<IPeriodStore>(),
                Substitute.For<IWorkflowStore>(),
                new CalculationResultStore(db, clock),
                Substitute.For<IBackgroundJobScheduler>(),
                new UnitOfWork(db),
                Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
                Substitute.For<ICurrentUser>(),
                clock);
            await handler.CompleteAsync(runId, new ModuleProfile(), CancellationToken.None);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>All findings of the integrity rules for this project at <paramref name="utcNow"/>.</summary>
    public async Task<List<CalcFinding>> FindingsAsync(DateTime utcNow)
    {
        await using var db = Sql.CreateContext();
        var outcomes = await new DataIntegrityInvariantChecks(db, utcNow)
            .RunAllAsync(100, CancellationToken.None, projectId: Doc.ProjectId);
        return [.. outcomes.SelectMany(o => o.Findings)];
    }

    public async Task<string?> StatusAsync(long runId)
        => (string?)await ScalarAsync($"SELECT Status FROM calc.CalculationRun WHERE Id = {runId};");

    public async Task<int> CountAsync(string sql) => (int)(await ScalarAsync(sql))!;

    public async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<object?> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return await command.ExecuteScalarAsync();
    }
}
