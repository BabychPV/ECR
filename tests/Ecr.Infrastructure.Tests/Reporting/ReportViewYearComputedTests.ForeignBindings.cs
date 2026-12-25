// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.ForeignBindings.cs
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>rpt-month-rows-by-field: the price of the owner month's number does not follow the bindings of other tables.</summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// A view reads the bindings of its own tables only. With 20 000 bindings of another template it reads the same pages and shows the
    /// same number: the stable view found the bindings of the owner months by a list of columns, so every read went through all bindings.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-wide-view-wrong-month")]
    public async Task The_owner_months_number_does_not_read_the_bindings_of_other_tables()
    {
        const int foreign = 20_000;
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await SeedCalcAsync(doc, v, await SeedYearAsync(doc, v));
            await GenerateAsync(v.VersionId, routing: false);
            var (otherId, _) = await NewTemplateAsync();
            var other = await AddVersionAsync(otherId);

            var views = new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") };
            string Query(string view) => $"SELECT COUNT([K_M09]) FROM rpt.[{view}] WHERE _DocumentId = {doc} AND [K_M09] IS NOT NULL";
            await ExecuteAsync("UPDATE STATISTICS cfg.CalculationBinding WITH FULLSCAN;");
            var before = new List<(int Rows, long Pages)>();
            foreach (var view in views)
            {
                before.Add(await PagesAsync(Query(view)));
            }

            await ExecuteAsync($"""
                INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
                SELECT {other.TableId}, {other.Cols["K_M09"]}, b.MethodologyId, CONCAT(N'F', n.N), N'{"{}"}', 1
                  FROM (SELECT TOP (1) MethodologyId FROM cfg.CalculationBinding WHERE TableDefId = {v.TableId}) AS b
                 CROSS JOIN (SELECT TOP ({foreign}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS x CROSS JOIN sys.all_columns AS y) AS n;
                UPDATE STATISTICS cfg.CalculationBinding WITH FULLSCAN;
                """);
            for (var i = 0; i < views.Length; i++)
            {
                var after = await PagesAsync(Query(views[i]));
                var report = $"{views[i].Replace(tpl, "T", StringComparison.Ordinal)}: {before[i]} without the foreign bindings, {after} with them";
                Assert.True(after.Rows > 0 && after.Rows == before[i].Rows, report);
                Assert.True(after.Pages <= before[i].Pages + 60, report);   // the bindings alone fill more than 150 pages
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }
}
