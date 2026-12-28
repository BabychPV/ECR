// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedEntryUsageTests.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// An entry of a list, a permit and a column that only an archived year uses are used: the answer to "where used" and the check before a
/// deletion are the same before and after the year goes to the archive.
/// </summary>
/// <remarks>The month is moved by the real <c>arc.usp_ArchiveYear</c>; the period is the one of <c>ArchiveFlagScopeTests</c>.</remarks>
[Collection("SqlServer")]
public sealed partial class ArchivedEntryUsageTests(SqlServerFixture sql)
{
    private const int Period = 202706;
    private static readonly string[] Codes = ["A", "B", "C", "D"];

    private static readonly string[] Questions =
    [
        "references", "references from outside", "documents of the entry", "documents of the permit", "documents of the type",
        "places of the permit", "documents by the history of a row", "documents by a part of a month", "values of the column",
    ];

    /// <summary>One transfer for all questions: a month that lies in the archive cannot be archived once more.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-8.14")]
    public async Task A_year_in_the_archive_still_uses_its_entries()
    {
        var used = await ArrangeAsync();
        var expected = Questions.Select(q => $"{q}: 1").ToList();
        Assert.Equal(expected, await AnswersAsync(used));
        var pages = await PagesAsync(used);

        var project = used.Document.ProjectId;
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {Period});
            EXEC arc.usp_ArchiveYear @ProjectId = {project}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};
            """);
        try
        {
            Assert.False(await db.TableInstances.AnyAsync(i => i.DocumentId == used.Document.DocumentId), "the month is still live");
            var answers = await AnswersAsync(used);
            Assert.True(expected.SequenceEqual(answers), string.Join("; ", answers));
            Assert.Equal(pages, await PagesAsync(used));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync(
                $"EXEC arc.usp_RestoreYear @ProjectId = {project}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};");
        }
    }

    private async Task<List<string>> AnswersAsync(Used used)
    {
        var answers = new List<string>();
        foreach (var question in Questions)
        {
            answers.Add($"{question}: {await AskAsync(used, question)}");
        }

        return answers;
    }

    /// <summary>The whole page "where used" of every permit: all months, the month, another month, and for somebody who sees another project.</summary>
    private async Task<List<string>> PagesAsync(Used used)
    {
        var pages = new List<string>();
        await using var db = sql.CreateContext();
        var permits = new PermitStore(db);
        foreach (var (name, permit) in new[] { ("cell", used.InCell), ("history", used.InHistory), ("part", used.InPart), ("header", used.InHeader) })
        {
            foreach (var month in new int?[] { null, Period, Period + 1 })
            {
                var page = await permits.FindUsagesAsync(permit, [used.Document.ProjectId], month, 10, CancellationToken.None);
                Assert.True(page.Usage.DocumentCount == (month == Period + 1 ? 0 : 1), $"{name} {month}: {page.Usage.DocumentCount} documents");
                pages.Add($"{name} {month}: {JsonSerializer.Serialize(page)}");
            }

            var foreign = await permits.FindUsagesAsync(permit, [-1], null, 10, CancellationToken.None);
            Assert.True(foreign.Usage.DocumentCount == 0 && foreign.Usage.Items.Count == 0, $"{name}: shown to somebody who does not see the project");
        }

        return pages;
    }

    private async Task<int> AskAsync(Used used, string question)
    {
        await using var db = sql.CreateContext();
        var registries = new RegistryStore(db);
        var permits = new PermitStore(db);
        int[] projects = [used.Document.ProjectId];
        var none = CancellationToken.None;
        return question switch
        {
            "references" => (await registries.CountReferencesAsync(used.InCell, none)).Total,
            "references from outside" => (await registries.CountReferencesFromOutsideAsync([used.InCell], none)).Total,
            "documents of the entry" => (await registries.FindEntryDocumentsAsync(used.InCell, projects, 10, none)).Total,
            "documents of the permit" => (await permits.CountUsedInDocumentsAsync([used.InCell], projects, none)).GetValueOrDefault(used.InCell),
            "documents of the type" => (await permits.CountTypeUsedInDocumentsAsync([used.RegistryId], projects, none)).GetValueOrDefault(used.RegistryId),
            "places of the permit" => (await permits.FindUsagesAsync(used.InCell, projects, null, 10, none)).Usage.DocumentCount,
            "documents by the history of a row" => (await registries.FindEntryDocumentsAsync(used.InHistory, projects, 10, none)).Total,
            "documents by a part of a month" => (await registries.FindEntryDocumentsAsync(used.InPart, projects, 10, none)).Total,
            "values of the column" => (await new WhereUsedStore(db).FindColumnUsageAsync(used.Document.ColumnDefIds[1], 10, none)).Items
                .Count(i => i.Kind == UsageKinds.Data),
            _ => throw new ArgumentOutOfRangeException(nameof(question)),
        };
    }

    /// <summary>One permit in a cell, one only in the history of the row, one only in a part of the month, one in the header and its history.</summary>
    private async Task<Used> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: Period, columnCount: 2, rowCount: 1);
        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create($"PRM_AR{tag}"), Text("Permit"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        var user = new User($"prar_{tag}", $"prar_{tag}", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        db.Users.Add(user);
        await db.SaveChangesAsync();
        RegistryEntry[] entries = [.. Codes.Select(c => new RegistryEntry(registry.Id, EcrCode.Create(c), Text(c)))];
        db.RegistryEntries.AddRange(entries);
        await db.SaveChangesAsync();

        var rowKey = await db.TableRows.Where(r => r.Id == document.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        db.PermitSegments.Add(PermitSegment.ForRow(
            document.DocumentId, document.TableDefId, null, rowKey, document.ColumnDefIds[0], new DateOnly(2027, 6, 15), entries[1].Id, user.Id,
            new DateTime(2027, 6, 15, 9, 0, 0, DateTimeKind.Utc)));
        db.CellPermitParts.Add(new CellPermitPart(
            Period, document.DocumentId, document.TableDefId, null, rowKey, document.ColumnDefIds[0], 1, entries[2].Id,
            new DateOnly(2027, 6, 1), new DateOnly(2027, 6, 14), 5m));
        var field = new HeaderFieldDef(document.TemplateVersionId, EcrCode.Create("PermitRef"), Text("Permit"), 1, CellDataType.Lookup);
        field.SetLookup(registry.Id);
        db.HeaderFieldDefs.Add(field);
        await db.SaveChangesAsync();
        db.DocumentHeaderValues.Add(new DocumentHeaderValue(
            document.DocumentId, field.Id, new DocumentHeaderValueData { ValueRegistryEntryId = entries[3].Id }));
        db.PermitSegments.Add(PermitSegment.ForHeader(
            document.DocumentId, field.Id, new DateOnly(2027, 6, 20), entries[3].Id, user.Id, new DateTime(2027, 6, 15, 9, 0, 0, DateTimeKind.Utc)));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsCalculated, IsEmpty)
            VALUES ({Period}, {document.RowIds[0]}, {document.ColumnDefIds[1]}, {document.TableDefId}, {entries[0].Id}, 0, 0)
            """);
        return new Used(document, registry.Id, entries[0].Id, entries[1].Id, entries[2].Id, entries[3].Id);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Used(TestDocument Document, int RegistryId, long InCell, long InHistory, long InPart, long InHeader);
}
