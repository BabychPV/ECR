// tests/Ecr.Infrastructure.Tests/Persistence/PeriodVersionsTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F447: finding the version of a document in its periods costs the same however many template versions there are.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F447")]
public sealed class PeriodVersionsTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Year = 2094;
    private const int Added = 400;

    /// <param name="ownTemplate">The document names its template; otherwise the version is the one of the project.</param>
    /// <param name="months">Periods asked for.</param>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 12)]
    [InlineData(false, 12)]
    public async Task The_price_does_not_grow_with_the_versions_of_other_templates(bool ownTemplate, int months)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: (Year * 100) + 1);
        for (var month = 2; month <= months; month++)
        {
            await builder.AddPeriodAsync(doc, new PeriodKey((Year * 100) + month));
        }

        await using var db = sql.CreateContext();
        var templateId = await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId).Select(v => v.TemplateId).SingleAsync();
        await db.Documents.Where(d => d.Id == doc.DocumentId)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.TemplateId, ownTemplate ? templateId : null));
        var keys = Enumerable.Range(1, months).Select(m => (Year * 100) + m).ToList();
        var query = from r in PeriodVersions.Of(
                        PeriodVersions.Each(db.Documents.Where(d => d.Id == doc.DocumentId)), db.Periods.Where(p => keys.Contains(p.PeriodKeyValue)))
                    join v in db.TemplateVersions on r.VersionId equals v.Id
                    select new { r.PeriodKey, v.Id, v.TemplateId };

        var found = await query.ToListAsync();
        Assert.Equal(keys, found.Select(r => r.PeriodKey).Order());
        Assert.All(found, r => Assert.Equal((doc.TemplateVersionId, templateId), (r.Id, r.TemplateId)));

        var before = await PagesAsync(query.ToQueryString());
        db.TemplateVersions.AddRange(Enumerable.Range(1, Added).Select(i =>
            new TemplateVersion(templateId, $"9.{i.ToString(CultureInfo.InvariantCulture)}.0.0", 1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))));
        await db.SaveChangesAsync();
        try
        {
            var after = await PagesAsync(query.ToQueryString());
            output.WriteLine($"PRICE {months} months: {before} pages, {after} with {Added} more versions");
            Assert.True(after <= before + (2 * months), $"{before} pages, {after} with {Added} more versions");
        }
        finally
        {
            await db.TemplateVersions.Where(v => v.TemplateId == templateId && v.Id != doc.TemplateVersionId).ExecuteDeleteAsync();
        }
    }

    private async Task<int> PagesAsync(string query)
    {
        var messages = new List<string>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SET STATISTICS IO ON;\n" + query + "\nOPTION (RECOMPILE);";
        await command.ExecuteNonQueryAsync();
        var pages = messages.SelectMany(m => Regex.Matches(m, @"logical reads (\d+)")).Sum(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        Assert.True(pages > 0, "No STATISTICS IO line: " + string.Join(" | ", messages));
        return pages;
    }
}
