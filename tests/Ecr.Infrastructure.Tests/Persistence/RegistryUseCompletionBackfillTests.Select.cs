using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary><c>tools/diagnostics/registry-use-complete-months.sql</c>: how many months the upgrade marks, read before it.</summary>
public sealed partial class RegistryUseCompletionBackfillTests
{
    /// <summary>
    /// Three months: a formula that names the registry (certain), one that reaches it over a lookup column, and a methodology that reaches
    /// it the same way (possible). Nothing is marked until the step has recorded the uses; then all three are, the upper bound.
    /// </summary>
    [Fact]
    public async Task Diagnostic_select_bounds_the_marked_months()
    {
        var registry = await RegistryAsync("S");
        var ofName = await _builder.BuildAsync();
        await DependencyAsync(await FormulaAsync(ofName, $"REGCOUNT('{registry.Code}')"), registry.Code, columnId: null);
        await PublishTemplateAsync(ofName);
        var ofColumn = await _builder.BuildAsync();
        var lookup = await LookupColumnAsync(ofColumn, registry);
        await DependencyAsync(await FormulaAsync(ofColumn, $"REGFIELD([{lookup}], 'RATE')"), code: null, await ColumnIdAsync(ofColumn, lookup));
        await PublishTemplateAsync(ofColumn);
        var ofMethodology = await _builder.BuildAsync();
        var version = await MethodologyAsync("S", $"REGFIELD(@{await LookupColumnAsync(ofMethodology, registry)}, 'RATE')", ofMethodology);
        TestDocument[] documents = [ofName, ofColumn, ofMethodology];
        foreach (var document in documents)
        {
            await MonthAsync(document, ReferenceEquals(document, ofMethodology) ? version : null);
        }

        var before = await SelectAsync();
        await using (var db = _builder.CreateContext())
        {
            (await db.RegistryDefs.SingleAsync(d => d.Id == registry.Id)).BumpDataRevision();
            await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None);
        }

        var after = await SelectAsync();

        // AtLeast, AtMost, of them out of date today, new at least, new at most.
        int[] expected = [1, 3, 0, 1, 3];
        Assert.Equal(expected, after["open"].Zip(before.GetValueOrDefault("open") ?? new int[5], (a, b) => a - b));
        Assert.Equal(0, await MarkedAsync(documents));

        await RunAsync([ofName.TemplateVersionId, ofColumn.TemplateVersionId], [version]);

        Assert.Equal(3, await MarkedAsync(documents));
    }

    private async Task<int> MarkedAsync(TestDocument[] documents)
    {
        await using var db = _builder.CreateContext();
        var marked = 0;
        foreach (var document in documents)
        {
            marked += await StaleResultsByIdsQuery.Documents(db, document.PeriodKey.Value, [document.DocumentId]).AnyAsync() ? 1 : 0;
        }

        return marked;
    }

    private async Task<int> ColumnIdAsync(TestDocument document, string code)
    {
        await using var db = _builder.CreateContext();
        return await db.ColumnDefs.Where(c => c.TableDefId == document.TableDefId && c.Code == code).Select(c => c.Id).SingleAsync();
    }

    /// <summary>The dependency a publication stores: a registry named in the text, or a cell of a column.</summary>
    private async Task DependencyAsync(int formulaId, string? code, int? columnId)
    {
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, RowKey, ColumnDefId, SortOrder)
            VALUES (0, {formulaId}, {(code is null ? 0 : 2)}, {code}, {columnId}, 1)
            """);
    }

    /// <summary>An open month with a current run; with a version - also with its result.</summary>
    private async Task MonthAsync(TestDocument document, int? versionId)
    {
        await using var db = _builder.CreateContext();
        var now = DateTime.UtcNow.AddHours(-1);
        (await db.Periods.SingleAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value))
            .TransitionTo(PeriodState.Open, now);
        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, now, document.DocumentId);
        run.Complete("Succeeded", now, null, null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        if (versionId is { } version)
        {
            var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await new CalculationResultStore(db, new TestClock(now)).WriteResultsAsync(
                run.Id,
                [new Ecr.Application.Ports.CalculationOutput(
                    document.DocumentId, "R-1", [new Ecr.Application.Ports.CalculationOutputValue(version, null, "OUT", 1m, unit)], [])],
                CancellationToken.None);
            await db.SaveChangesAsync();
        }

        // The clock of the application, as in the product: the edit that follows has it too, the one of the server may be some ms away.
        await db.Database.ExecuteSqlAsync(
            $"UPDATE calc.CalculationRun SET StartedAt = {DateTime.UtcNow}, InputsAsOfUtc = NULL WHERE Id = {run.Id}");
    }

    private async Task<Dictionary<string, int[]>> SelectAsync()
    {
        var root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "tools", "diagnostics")))
        {
            root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar)) ?? throw new DirectoryNotFoundException("tools/diagnostics");
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The text is a file of this repository.
        command.CommandText = await File.ReadAllTextAsync(Path.Combine(root, "tools", "diagnostics", "registry-use-complete-months.sql"));
#pragma warning restore CA2100
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new Dictionary<string, int[]>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            rows[reader.GetString(0)] =
                [.. Enumerable.Range(1, 5).Select(i => Convert.ToInt32(reader.GetValue(i), CultureInfo.InvariantCulture))];
        }

        return rows;
    }
}
