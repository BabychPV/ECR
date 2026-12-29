// tests/Ecr.Api.Tests/PermitUsagesHttpTests.Renamed.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F327: "where used" of a permit after the project moved to a version that names its column or its table otherwise.</summary>
public sealed partial class PermitUsagesHttpTests
{
    /// <summary>
    /// The months of the two cells stay on version 1, the project goes on with version 2 from the next month. Their places are named as before, and
    /// so is the later permit of the row, which the move took to the column of version 2.
    /// </summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("column")]
    [InlineData("table")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F327")]
    public async Task Places_in_the_months_before_a_move_are_named_whatever_it_renamed(string renamed)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await MoveFromNextMonthAsync(s, renamed).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, s.Writer).ConfigureAwait(true);

        var usages = await GetAsync(writer, app, $"/api/v1/permits/{s.Active}/usages").ConfigureAwait(true);
        Assert.Equal(["header", "cell", "cell"], Kinds(usages));
        Assert.Equal(3, usages.GetProperty("linkCount").GetInt32());
        Assert.Equal(
            [(s.PreviousPeriod, s.TableCode, s.PermitColumnCode), (s.Period, s.TableCode, s.PermitColumnCode)],
            usages.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").GetString() == "cell")
                .Select(i => (i.GetProperty("periodKey").GetInt32(), i.GetProperty("tableCode").GetString()!, i.GetProperty("fieldCode").GetString()!)).ToList());

        var history = await GetAsync(writer, app, $"/api/v1/permits/{s.Unused}/usages").ConfigureAwait(true);
        Assert.Equal(["history"], Kinds(history));
        Assert.Equal(s.PreviousPeriod, history.GetProperty("items")[0].GetProperty("linkPeriodKey").GetInt32());
    }

    /// <summary>A column of version 1 that is closed to the reader stays closed after the move: its cells are neither named nor counted.</summary>
    [Theory]
    [InlineData("column")]
    [InlineData("table")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F327")]
    public async Task A_closed_column_of_the_months_before_a_move_stays_closed(string renamed)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var reader = await RestrictedReaderAsync(s, "column").ConfigureAwait(true);
        await MoveFromNextMonthAsync(s, renamed).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var restricted = await SignedInAsync(app, reader).ConfigureAwait(true);

        var usages = await GetAsync(restricted, app, $"/api/v1/permits/{s.Active}/usages").ConfigureAwait(true);

        Assert.Equal(["header"], Kinds(usages));
        Assert.Equal(1, usages.GetProperty("linkCount").GetInt32());
    }

    /// <summary>The history of a row is read in each month by the column of the version that month is on, as the page of the document is.</summary>
    /// <param name="renamed">What the move renamed.</param>
    /// <param name="closedNow">The column of version 2 is the closed one; otherwise that of version 1, the version of both months.</param>
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("column", false)]
    [InlineData("table", false)]
    [InlineData("nothing", true)]
    [InlineData("column", true)]
    [InlineData("table", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F327")]
    public async Task The_history_of_a_row_follows_the_column_of_each_month(string renamed, bool closedNow)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var reader = await RestrictedReaderAsync(s, "column").ConfigureAwait(true);
        var columnNow = await MoveFromNextMonthAsync(s, renamed).ConfigureAwait(true);
        if (closedNow)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE sec.ResourceGrant SET ResourceId = {columnNow} WHERE ResourceId = {s.PermitColumnId} AND ResourceKind = {(byte)ResourceKind.Column} AND IsDeny = 1").ConfigureAwait(true));
        }

        using var app = new EcrApiFactory(sql);
        using var restricted = await SignedInAsync(app, reader).ConfigureAwait(true);

        var history = await GetAsync(restricted, app, $"/api/v1/permits/{s.Unused}/usages").ConfigureAwait(true);

        Assert.Equal(closedNow ? ["history"] : [], Kinds(history));
    }

    /// <summary>Version 2 with the same sheet, table and columns but for what was renamed, the pairs a move keeps, and a later permit of the first row on it. Its permit column.</summary>
    private async Task<int> MoveFromNextMonthAsync(Scenario s, string renamed)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var now = DateTime.UtcNow;
        var old = s.Document;
        var version = new TemplateVersion(old.TemplateId, "2.0.0", 1, now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var sheet = new SheetDef(version.Id, EcrCode.Create(s.SheetCode), Text("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var table = new TableDef(
            sheet.Id, EcrCode.Create(renamed == "table" ? "NEW_" + s.TableCode : s.TableCode), Text("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Mixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var before = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == old.TableDefId).OrderBy(c => c.Ordinal).ToListAsync().ConfigureAwait(false);
        var after = before.Select(c =>
        {
            var column = new ColumnDef(
                table.Id, EcrCode.Create(renamed == "column" && c.Id == s.PermitColumnId ? "NEW_" + c.Code : c.Code), Text("Column"), c.Ordinal, c.DataType);
            if (c.LookupRegistryDefId is { } registry)
            {
                column.SetLookup(registry);
            }

            return column;
        }).ToList();
        db.ColumnDefs.AddRange(after);
        version.Publish(1, now);
        await db.SaveChangesAsync().ConfigureAwait(false);

        // As the move keeps them: every column of a renamed table, else the renamed column.
        foreach (var (from, to) in before.Zip(after).Where(p => renamed == "table" || p.First.Code != p.Second.Code))
        {
            db.ColumnRenames.Add(new ColumnRename(from.Id, to.Id));
            db.ColumnRenameProjects.Add(new ColumnRenameProject(from.Id, to.Id, old.ProjectId));
        }

        var month = new DateOnly(s.Period / 100, s.Period % 100, 1).AddMonths(1);
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(old.ProjectId, old.TemplateId, s.PreviousPeriod, old.TemplateVersionId),
            new ProjectTemplateVersion(old.ProjectId, old.TemplateId, (month.Year * 100) + month.Month, version.Id));
        db.PermitSegments.Add(PermitSegment.ForRow(
            old.DocumentId, table.Id, null, s.FirstRowKey, after[before.FindIndex(c => c.Id == s.PermitColumnId)].Id,
            new DateOnly(s.PreviousPeriod / 100, s.PreviousPeriod % 100, 1), s.Unused, s.WriterId, now));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.ProjectTemplate SET CurrentTemplateVersionId = {version.Id} WHERE ProjectId = {old.ProjectId} AND TemplateId = {old.TemplateId};
            UPDATE doc.Project SET TemplateVersionId = {version.Id} WHERE Id = {old.ProjectId};
            """).ConfigureAwait(false);
        return after[before.FindIndex(c => c.Id == s.PermitColumnId)].Id;
    }
}
