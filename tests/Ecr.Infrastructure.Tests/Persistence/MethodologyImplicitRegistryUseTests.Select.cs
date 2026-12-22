using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary><c>tools/diagnostics/implicit-registry-use-months.sql</c>: the numbers the owner decides on before the upgrade.</summary>
public sealed partial class MethodologyImplicitRegistryUseTests
{
    /// <summary>
    /// A small known world; the shared database may hold other months, so the counts are compared as differences. Columns: out of date
    /// by an implicit use, of them out of date today, newly out of date, new by substances, new by the row filter only.
    /// </summary>
    [Fact]
    public async Task Diagnostic_select_counts_a_known_world()
    {
        var before = await SelectAsync();
        var (substances, status, named) = (await RegistryAsync("A"), await RegistryAsync("B"), await RegistryAsync("C"));
        var version = await PublishAsync(UseKind.FormulaSubstances, substances, "1");
        var filtered = await PublishAsync(UseKind.RowActivityFilter, status, "2");
        var alsoNamed = await PublishAsync(UseKind.FormulaSubstances, substances, "3");
        _ = await MonthAsync(version, PeriodState.Open);
        _ = await MonthAsync(filtered, PeriodState.Open);
        _ = await MonthAsync(alsoNamed, PeriodState.Open);
        _ = await MonthAsync(version, PeriodState.Closed);
        var approved = await MonthAsync(version, PeriodState.Open);
        var archived = await MonthAsync(version, PeriodState.Closed);
        await using (var db = Context())
        {
            // This version is out of date already today: it also names a registry that will change.
            db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(alsoNamed, "F1", named.DefId, "X"));
            var sheet = new ApprovalState(approved.DocumentId, approved.SheetDefId, approved.PeriodKey.Value);
            sheet.Submit(1, DateTime.UtcNow);
            sheet.Approve(2, DateTime.UtcNow);
            db.Add(sheet);
            await db.SaveChangesAsync();
            await db.Projects.Where(p => p.Id == archived.ProjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProjectStatus.Archived));
            await SubjectMonthsAsync(db, version);
        }

        Assert.Empty(Difference(before, await SelectAsync()));

        await EditCodeAsync(substances);
        await EditCodeAsync(status);
        await EditCodeAsync(named);

        string[] expected =
        [
            "calculation subject/approved: 1 0 1 1 0",
            "calculation subject/open: 1 0 1 1 0",
            "document/approved: 1 0 1 1 0",
            "document/archived project: 1 0 1 1 0",
            "document/closed: 1 0 1 1 0",
            "document/open: 3 1 2 1 1",
        ];
        Assert.Equal(expected, Difference(before, await SelectAsync()));

        // The same numbers without the records: the statement is run on a copy that has not been upgraded.
        await using (var db = Context())
        {
            await db.RegistryUses
                .Where(u => u.SourceKind == 1 && u.FormulaCode != "F1"
                            && (u.SourceId == version || u.SourceId == filtered || u.SourceId == alsoNamed))
                .ExecuteDeleteAsync();
        }

        Assert.Equal(expected, Difference(before, await SelectAsync()));
    }

    /// <summary>Calculated before the change: an open and an approved month; calculated after it: one more open month.</summary>
    private async Task SubjectMonthsAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, int versionId)
    {
        var source = new DataSource(EcrCode.Create("IS" + _tag), Text("source"), ExternalTransport.Sql, "sql://test", "secret-" + _tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var methodologyId = await db.MethodologyVersions.Where(v => v.Id == versionId).Select(v => v.MethodologyId).SingleAsync();
        var subject = new CalcSubject(
            "IU" + _tag, "Test " + _tag, source.Id, "SELECT 1", "EFID", "StartTime", methodologyId, CalcSubjectGrain.Event, null);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, SourceRows, ResultRows, LastRunId, CalculatedAt)
            VALUES ({subject.Id}, 202601, 0, 1, 1, 1, SYSUTCDATETIME()),
                   ({subject.Id}, 202602, 1, 1, 1, 1, SYSUTCDATETIME()),
                   ({subject.Id}, 202603, 0, 1, 1, 1, '2999-01-01')
            """);
    }

    private static List<string> Difference(Dictionary<string, int[]> before, Dictionary<string, int[]> after)
        => [.. after
            .Select(r => (r.Key, Counts: r.Value.Zip(before.GetValueOrDefault(r.Key) ?? new int[r.Value.Length], (a, b) => a - b).ToArray()))
            .Where(r => r.Counts.Any(c => c != 0))
            .Select(r => $"{r.Key}: {string.Join(' ', r.Counts)}")
            .Order(StringComparer.Ordinal)];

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
        command.CommandText = await File.ReadAllTextAsync(Path.Combine(root, "tools", "diagnostics", "implicit-registry-use-months.sql"));
#pragma warning restore CA2100
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new Dictionary<string, int[]>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            rows[$"{reader.GetString(0)}/{reader.GetString(1)}"] =
                [.. Enumerable.Range(2, 5).Select(i => Convert.ToInt32(reader.GetValue(i), CultureInfo.InvariantCulture))];
        }

        return rows;
    }
}
