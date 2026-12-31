using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F149: the setup of a run is stored with the run as a fingerprint and compared with that of the next run. The text it is made of was put
/// together by the server in tempdb: with thousands of bindings that cost many times more pages than the bindings themselves.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class RunSetupFingerprintTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Period = 202603;

    /// <summary>
    /// The statement the stored fingerprints were made by, word for word. With another fingerprint every month of every document would count as
    /// changed once after the update.
    /// </summary>
    private const string Stored = """
        WITH used AS (
            SELECT DISTINCT TOP (2147483647) i.TableDefId AS Id
              FROM doc.Document AS d
             INNER LOOP JOIN doc.Period AS p WITH (FORCESEEK (UQ_Period (ProjectId, PeriodKey)))
                ON p.ProjectId = d.ProjectId AND p.PeriodKey BETWEEN {1} AND {2}
             INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id
             WHERE d.Id = {0}),
        bound AS (
            SELECT b.Id, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson, b.IsActive
              FROM used AS u
             INNER LOOP JOIN cfg.CalculationBinding AS b WITH (FORCESEEK (IX_CalculationBinding_Table (TableDefId))) ON b.TableDefId = u.Id)
        SELECT CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
                   (SELECT CONCAT(u.Id, N',') AS [text()] FROM used AS u ORDER BY u.Id
                       FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'|',
                   (SELECT CONCAT(b.Id, N':', b.ColumnDefId, N':', b.MethodologyId, N':', b.OutputCode, N':', b.IsActive, N':', b.MatchJson, N',') AS [text()]
                      FROM bound AS b ORDER BY b.Id
                       FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'|',
                   (SELECT CONCAT(v.Id, N':', v.Status, N',') AS [text()]
                      FROM (SELECT DISTINCT TOP (2147483647) b.MethodologyId AS Id FROM bound AS b) AS m
                     INNER LOOP JOIN calc.MethodologyVersion AS v WITH (FORCESEEK (UQ_MethodologyVersion (MethodologyId))) ON v.MethodologyId = m.Id
                     WHERE v.Status <> 0
                     ORDER BY v.Id
                       FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'))), 2) AS Setup,
               (SELECT CONCAT(i.PeriodKey, N':', i.Id, N',') AS [text()]
                  FROM doc.Document AS d
                 INNER LOOP JOIN doc.Period AS p WITH (FORCESEEK (UQ_Period (ProjectId, PeriodKey)))
                    ON p.ProjectId = d.ProjectId AND p.PeriodKey BETWEEN {1} AND {2}
                 INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                    ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id
                 WHERE d.Id = {0}
                 ORDER BY i.PeriodKey, i.Id
                   FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)') AS Tables
        """;

    /// <summary>The fingerprint and the tables are those of the statement before, whatever stands in the texts of the bindings.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    public async Task The_fingerprint_is_the_one_stored_before(int bindings)
    {
        var (builder, document) = await ArrangeAsync(bindings);
        await using var db = builder.CreateContext();

        var stored = (await db.Database.SqlQueryRaw<StoredRow>(Stored, document.DocumentId, Period / 100 * 100, (Period / 100 * 100) + 99).ToListAsync()).Single();
        var read = await RecalculationJob.ReadSetupAsync(db, document.DocumentId, Period / 100, null, CancellationToken.None);

        Assert.Equal(stored.Setup, read!.Setup);
        Assert.Equal(
            stored.Tables ?? string.Empty,
            string.Concat(read.Tables.OrderBy(t => t.Key).SelectMany(t => t.Value.Select(id => string.Create(CultureInfo.InvariantCulture, $"{t.Key}:{id},")))));
    }

    /// <summary>
    /// F400: numbers of a sum over a hidden owner depend on the switch. On - another setup; off, also as a stored value - the one stored before.
    /// </summary>
    [Theory]
    [Trait("Requirement", "F400-1")]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public async Task The_switch_of_hidden_owners_is_part_of_the_setup_when_it_is_on(string value, bool differs)
    {
        var (builder, document) = await ArrangeAsync(3);
        await using var db = builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {HiddenOwnerRules.SettingKey}");
        var before = await RecalculationJob.ReadSetupAsync(db, document.DocumentId, Period / 100, null, CancellationToken.None);

        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO sys_ecr.SystemSetting ([Key], Value, ModifiedAt) VALUES ({HiddenOwnerRules.SettingKey}, {value}, SYSUTCDATETIME())");
        var after = await RecalculationJob.ReadSetupAsync(db, document.DocumentId, Period / 100, null, CancellationToken.None);

        Assert.Equal(differs, before!.Setup != after!.Setup);
        Assert.Equal((false, differs), (before.GivesReason, after.GivesReason));
        await transaction.RollbackAsync();
    }

    /// <summary>The pages grow as the bindings do: a page holds many of them.</summary>
    [Fact]
    public async Task The_price_is_that_of_reading_the_bindings()
    {
        const int Many = 3000;
        var (builder, document) = await ArrangeAsync(Many);
        await using var db = builder.CreateContext();
        var (pages, _) = await PagesOf.SmallestAsync(
            db, () => RecalculationJob.ReadSetupAsync(db, document.DocumentId, Period / 100, null, CancellationToken.None));

        output.WriteLine($"{Many} bindings: {pages} pages");
        Assert.InRange(pages, 1, Many / 5);
    }

    private async Task<(TestDocumentBuilder Builder, TestDocument Document)> ArrangeAsync(int bindings)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(Period);
        await using var db = builder.CreateContext();
        var methodologies = Enumerable.Range(1, 3)
            .Select(n => new Methodology(EcrCode.Create($"F{n}{Guid.NewGuid():N}"[..16]), new LocalizedText(new Dictionary<string, string> { ["en"] = "invented" })))
            .ToList();
        db.Methodologies.AddRange(methodologies);
        await db.SaveChangesAsync();

        // The ids of the versions go across the methodologies, and one version is a draft.
        foreach (var number in new[] { "1.0", "2.0" })
        {
            foreach (var methodology in methodologies.AsEnumerable().Reverse())
            {
                db.MethodologyVersions.Add(new MethodologyVersion(methodology.Id, number, CalculationLevel.Configuration, 1, DateTime.UtcNow));
                await db.SaveChangesAsync();
            }
        }

        var draft = methodologies[0].Id;
        await db.MethodologyVersions.Where(v => v.MethodologyId != draft && methodologies.Select(m => m.Id).Contains(v.MethodologyId))
            .ExecuteUpdateAsync(v => v.SetProperty(x => x.Status, TemplateVersionStatus.Deprecated));
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
            SELECT {0}, {1}, {3} + n.N % 3, CONCAT(N'OUT_', n.N), CONCAT(N'{{"rowKey":"$row","a<b & c":"Число ', n.N, N'"}}', NCHAR(13), NCHAR(10)), n.N % 2
              FROM (SELECT TOP ({2}) ROW_NUMBER() OVER (ORDER BY a.object_id, a.column_id, b.object_id) AS N FROM sys.all_columns AS a CROSS JOIN sys.objects AS b) AS n
             ORDER BY n.N DESC;
            """,
            document.TableDefId, document.ColumnDefIds[0], bindings, methodologies.Min(m => m.Id));
        return (builder, document);
    }

    private sealed record StoredRow(string Setup, string? Tables);
}
