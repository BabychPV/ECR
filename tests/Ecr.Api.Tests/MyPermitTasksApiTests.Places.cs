// tests/Ecr.Api.Tests/MyPermitTasksApiTests.Places.cs
using System.Net;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F295: which place of a document needs its permit, and whether the reader sees that place.</summary>
public sealed partial class MyPermitTasksApiTests
{
    /// <summary>A renewal that has ended, or ends within the same thirty days, leaves the documents without a permit: the used one stays.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_renewal_that_ends_soon_or_has_ended_is_no_replacement()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("RENEWAL-ENDED", -300).ConfigureAwait(true);
        await kit.PermitAsync("RENEWAL-ENDED", -20, from: -300).ConfigureAwait(true);
        await kit.UsedAsync("RENEWAL-ENDS", -2).ConfigureAwait(true);
        await kit.PermitAsync("RENEWAL-ENDS", 10, from: -2).ConfigureAwait(true);
        await kit.UsedAsync("RENEWAL-LASTS", -2).ConfigureAwait(true);
        await kit.PermitAsync("RENEWAL-LASTS", 31, from: -2).ConfigureAwait(true);

        Assert.Equal([("RENEWAL-ENDED", -300), ("RENEWAL-ENDS", -2)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>What a year layout keeps in its first month counts all year, also when that month is closed.</summary>
    [Theory]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    [InlineData(TableLayoutKind.Static)]
    [InlineData(TableLayoutKind.MonthsInRows)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_table_kept_in_the_first_month_of_the_year_uses_its_permit_after_that_month_is_closed(TableLayoutKind layout)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UseInFirstMonthAsync(await kit.PermitAsync("ENDED", 0).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInFirstMonthAsync(await kit.PermitAsync("ENDING", 5).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.LayoutAsync(layout).ConfigureAwait(true);
        await kit.KeepTheYearOnceAsync().ConfigureAwait(true);
        if (Today.Month > 1)
        {
            await kit.CloseMonthBeforeAsync().ConfigureAwait(true);
        }

        Assert.Equal([("ENDED", 0), ("ENDING", 5)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>
    /// The last word of a row counts: deleted later, or its permit cleared later, it needs none. A later row where no permit was chosen yet says
    /// nothing, whether somebody has filled its other cells or not: it still has to get one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_row_deleted_later_or_whose_permit_is_cleared_later_needs_none()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.EndRowAsync(await kit.UseInRowBeforeAsync(await kit.PermitAsync("DELETED-LATER", 5).ConfigureAwait(true)).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.FillRowAsync(await kit.UseInRowBeforeAsync(await kit.PermitAsync("CLEARED-LATER", 6).ConfigureAwait(true)).ConfigureAwait(true), clearPermit: true).ConfigureAwait(true);
        await kit.FillRowAsync(await kit.UseInRowBeforeAsync(await kit.PermitAsync("NOT-CHOSEN-YET", 9).ConfigureAwait(true)).ConfigureAwait(true), clearPermit: false).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("NOT-FILLED-YET", 7).ConfigureAwait(true)).ConfigureAwait(true);
        var next = await kit.PermitAsync("NEXT", 400).ConfigureAwait(true);
        var history = await kit.UseInRowBeforeAsync(next).ConfigureAwait(true);
        await kit.FollowInRowAsync(history, await kit.PermitAsync("HISTORY-DELETED-LATER", 8).ConfigureAwait(true), -200).ConfigureAwait(true);
        await kit.EndRowAsync(history).ConfigureAwait(true);

        Assert.Equal([("NOT-FILLED-YET", 7), ("NOT-CHOSEN-YET", 9)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>A month that is closed is finished work, though another month of the project is open.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_permit_that_only_a_closed_month_uses_asks_for_nothing()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("CLOSED-MONTH", 5).ConfigureAwait(true)).ConfigureAwait(true);
        var next = await kit.PermitAsync("NEXT", 400).ConfigureAwait(true);
        var row = await kit.UseInRowBeforeAsync(next).ConfigureAwait(true);
        await kit.FollowInRowAsync(row, await kit.PermitAsync("HISTORY-OPEN-MONTH", 6).ConfigureAwait(true), -200).ConfigureAwait(true);
        await kit.UsedAsync("OPEN-MONTH", 7).ConfigureAwait(true);
        await kit.CloseMonthBeforeAsync().ConfigureAwait(true);

        Assert.Equal([("HISTORY-OPEN-MONTH", 6), ("OPEN-MONTH", 7)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>The same limits as "Where used": a place the reader may not see is not told by its permit, and does not fill the page.</summary>
    [Theory]
    [InlineData("sheet")]
    [InlineData("table")]
    [InlineData("column")]
    [InlineData("month")]
    [InlineData("registry")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_place_the_reader_may_not_see_is_not_named(string limit)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("IN-ROW", 5).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInHeaderAsync(await kit.PermitAsync("IN-HEADER", 6).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal([("IN-ROW", 5), ("IN-HEADER", 6)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);

        var reader = await kit.LimitedUserAsync(limit).ConfigureAwait(true);
        var (tasks, body) = await kit.TasksAsync(reader, "?limit=1").ConfigureAwait(true);

        // The header is seen by everybody who sees the document; a registry denied in the project is denied there too.
        Assert.Equal(limit == "registry" ? [] : [("IN-HEADER", 6)], tasks);
        Assert.False(body.GetProperty("hasMore").GetBoolean());
    }

    /// <summary>A move to a new version of the template renames the column: the row is still the same place.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_renamed_column_is_the_same_place_after_a_move_to_another_version()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var next = await kit.PermitAsync("NEXT", 400).ConfigureAwait(true);
        var byCell = await kit.UseInRowBeforeAsync(await kit.PermitAsync("NEXT-IN-A-CELL", 4).ConfigureAwait(true)).ConfigureAwait(true);
        var byHistory = await kit.UseInRowBeforeAsync(await kit.PermitAsync("NEXT-IN-THE-HISTORY", 5).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("NOTHING-FOLLOWS", 6).ConfigureAwait(true)).ConfigureAwait(true);
        var last = await kit.UseInRowBeforeAsync(next).ConfigureAwait(true);
        await kit.MoveCurrentMonthAsync().ConfigureAwait(true);
        await kit.UseInRowAsync(next, row: byCell).ConfigureAwait(true);
        await kit.FollowInRowAsync(byHistory, next, 5).ConfigureAwait(true);
        await kit.FollowInRowAsync(last, await kit.PermitAsync("LAST-OF-HISTORY", 7).ConfigureAwait(true), -200).ConfigureAwait(true);

        Assert.Equal([("NOTHING-FOLLOWS", 6), ("LAST-OF-HISTORY", 7)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>
    /// The new version gives the old code to another column. The renamed column is the old one only in the project whose move renamed it, and two
    /// columns of one version are never the same place: what one of them says does not end the need of the other.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_new_column_under_the_old_code_is_another_place(bool renamedByThisProject)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var next = await kit.PermitAsync("NEXT", 400).ConfigureAwait(true);
        var before = await kit.UseInRowBeforeAsync(await kit.PermitAsync("IN-THE-OLD-COLUMN", 6).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.MoveCurrentMonthAsync(newColumnUnderOldCode: true, renamedByThisProject).ConfigureAwait(true);
        var both = await kit.UseInNewColumnAsync(await kit.PermitAsync("IN-THE-NEW-COLUMN", 5).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.FollowInRowAsync(both, next, -20).ConfigureAwait(true);
        await kit.UseInNewColumnAsync(next, before).ConfigureAwait(true);

        Assert.Equal(
            renamedByThisProject ? [("IN-THE-NEW-COLUMN", 5), ("IN-THE-OLD-COLUMN", 6)] : [("IN-THE-NEW-COLUMN", 5)],
            (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>
    /// The rule of the reports is silent while the database has no permit change at all. A code that a rename of the project names then proves nothing,
    /// and the permit is rather shown once too often than hidden.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_new_column_under_the_old_code_hides_nothing_without_any_permit_change()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var before = await kit.UseInRowBeforeAsync(await kit.PermitAsync("IN-THE-OLD-COLUMN", 6).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.MoveCurrentMonthAsync(newColumnUnderOldCode: true).ConfigureAwait(true);
        await kit.UseInNewColumnAsync(await kit.PermitAsync("NEXT", 400).ConfigureAwait(true), before).ConfigureAwait(true);

        // The changes that other tests left come back with the end of the transaction.
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(true);
        await db.PermitSegments.ExecuteDeleteAsync().ConfigureAwait(true);
        var places = await new PermitTaskStore(db).ListAsync(
            [kit.Registry], [kit.Document.ProjectId], Today, Today.AddDays(30), false, CancellationToken.None).ConfigureAwait(true);
        await transaction.RollbackAsync().ConfigureAwait(true);

        Assert.Equal(["IN-THE-OLD-COLUMN"], places.Select(p => p.Number));
    }

    /// <summary>Only a project of months keeps a table once a year: every quarter has a permit of its own, and a closed one needs none.</summary>
    [Theory]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    [InlineData(TableLayoutKind.MonthsInRows)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_quarter_of_a_year_layout_has_its_own_permit(TableLayoutKind layout)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("CLOSED-QUARTER", 5).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UsedAsync("OPEN-QUARTER", 6).ConfigureAwait(true);
        await kit.LayoutAsync(layout).ConfigureAwait(true);
        await kit.KeepTheYearOnceAsync().ConfigureAwait(true);
        await kit.QuartersAsync().ConfigureAwait(true);
        await kit.CloseMonthBeforeAsync().ConfigureAwait(true);

        Assert.Equal([("OPEN-QUARTER", 6)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>A permit column of a month belongs to that month: what the first month has in it is a leftover.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_permit_column_of_a_month_counts_in_that_month()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("ITS-MONTH", 5).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("LEFTOVER", 6).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.LayoutAsync(TableLayoutKind.MonthsInColumns).ConfigureAwait(true);
        await kit.ColumnOfTheCurrentMonthAsync().ConfigureAwait(true);
        await kit.KeepTheYearOnceAsync().ConfigureAwait(true);

        Assert.Equal([("ITS-MONTH", 5)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>What is not shown in the document is not used by it: a sheet left out, a column or a header field removed from the template.</summary>
    [Theory]
    [InlineData("sheet left out")]
    [InlineData("column removed")]
    [InlineData("header field removed")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task What_the_document_does_not_show_is_not_used(string hidden)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("IN-ROW", 5).ConfigureAwait(true);
        await kit.FollowInRowAsync(await kit.UseInRowAsync(await kit.PermitAsync("NEXT", 400).ConfigureAwait(true)).ConfigureAwait(true),
            await kit.PermitAsync("IN-HISTORY", 6).ConfigureAwait(true), -20).ConfigureAwait(true);
        await kit.UseInHeaderAsync(await kit.PermitAsync("IN-HEADER", 7).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.HideAsync(hidden).ConfigureAwait(true);

        Assert.Equal(
            hidden == "header field removed" ? [("IN-ROW", 5), ("IN-HISTORY", 6)] : [("IN-HEADER", 7)],
            (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>The client asks for who may write any registry; when it is not one of a permit type, there is nothing to do and no error.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task Who_may_write_only_another_registry_gets_an_empty_list()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("DUE", 5).ConfigureAwait(true);
        var other = await kit.UserAsync(
            ["Registry.View", "Document.View"], project: true, registry: GrantLevel.Write, registryId: await kit.OtherRegistryAsync().ConfigureAwait(true)).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.OK, await kit.StatusAsync(other).ConfigureAwait(true));
        Assert.Empty((await kit.TasksAsync(other).ConfigureAwait(true)).Tasks);
    }

    internal sealed partial class Kit
    {
        /// <summary>The table and the permit column of the current month after <see cref="MoveCurrentMonthAsync"/>.</summary>
        private (int Table, int Column)? _moved;

        /// <summary>The column that has the old code of the permit column in the new version.</summary>
        private int _newColumn;

        public Task QuartersAsync()
            => RunAsync($"UPDATE doc.Project SET PeriodKind = {(byte)PeriodKind.Quarterly} WHERE Id = {Document.ProjectId}");

        public Task ColumnOfTheCurrentMonthAsync()
            => RunAsync($"UPDATE cfg.ColumnDef SET IsMonthColumn = 1, MonthNumber = {Today.Month} WHERE Id = {_ids.Column}");

        /// <summary>The permit in the current month, in the column that got the old code. Returns the key of the row.</summary>
        public async Task<string> UseInNewColumnAsync(long permit, string? row = null)
        {
            var renamed = _moved;
            _moved = (renamed!.Value.Table, _newColumn);
            var key = await UseInRowAsync(permit, row: row).ConfigureAwait(false);
            _moved = renamed;
            return key;
        }

        public Task LayoutAsync(TableLayoutKind layout)
            => RunAsync($"UPDATE cfg.TableDef SET LayoutKind = {(byte)layout} WHERE Id = {Document.TableDefId}");

        public Task CloseMonthBeforeAsync() => CloseAsync(_before.PeriodKey.Value);

        public Task CloseCurrentMonthAsync() => CloseAsync(Document.PeriodKey.Value);

        /// <summary>The row is deleted in the current month.</summary>
        public Task EndRowAsync(string row)
            => RunAsync($"""
                UPDATE doc.TableRow SET IsDeleted = 1
                 WHERE PeriodKey = {Document.PeriodKey.Value} AND TableInstanceId = {Document.TableInstanceId} AND RowKey = {row}
                """);

        /// <summary>The row of the current month has a text; its permit is cleared, or was never chosen.</summary>
        public async Task FillRowAsync(string row, bool clearPermit)
        {
            await using var db = _sql.CreateContext();
            var target = await db.TableRows.SingleAsync(r => r.PeriodKeyValue == Document.PeriodKey.Value
                && r.TableInstanceId == Document.TableInstanceId && r.RowKeyValue == row).ConfigureAwait(false);
            db.CellValues.Add(new CellValue(
                new CellAddress(Document.PeriodKey, target.Id, Document.ColumnDefIds[0]), Document.TableDefId, new CellValueData { ValueString = "Flare" }));
            if (clearPermit)
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(Document.PeriodKey, target.Id, _ids.Column), Document.TableDefId, new CellValueData { IsEmpty = true }));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        public async Task HideAsync(string what)
        {
            if (what == "column removed")
            {
                await RunAsync($"UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE Id = {_ids.Column}").ConfigureAwait(false);
            }
            else if (what == "header field removed")
            {
                await RunAsync($"UPDATE cfg.HeaderFieldDef SET IsDeleted = 1 WHERE Id = {_ids.HeaderField}").ConfigureAwait(false);
            }
            else
            {
                await using var db = _sql.CreateContext();
                if (!await db.DocumentSheets.AnyAsync(s => s.DocumentId == Document.DocumentId).ConfigureAwait(false))
                {
                    db.DocumentSheets.Add(new DocumentSheet(Document.DocumentId, Document.SheetDefId));
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }

                await RunAsync($"UPDATE doc.DocumentSheet SET IsIncluded = 0 WHERE DocumentId = {Document.DocumentId}").ConfigureAwait(false);
            }
        }

        /// <summary>The current month goes to a new version of the template, where the permit column has another code.</summary>
        public async Task MoveCurrentMonthAsync(bool newColumnUnderOldCode = false, bool renamedByThisProject = true)
        {
            await using var db = _sql.CreateContext();
            var version = new TemplateVersion(Document.TemplateId, "2.0.0", 1, DateTime.UtcNow);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var sheet = new SheetDef(version.Id, EcrCode.Create(Document.SheetCode), Text("Sheet"), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var code = await db.TableDefs.Where(t => t.Id == Document.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
            var table = new TableDef(sheet.Id, EcrCode.Create(code), Text("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Mixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var column = new ColumnDef(table.Id, EcrCode.Create("RENAMED"), Text("Permit"), 1, CellDataType.Lookup);
            column.SetLookup(_ids.Registry);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync().ConfigureAwait(false);
            if (newColumnUnderOldCode)
            {
                var old = await db.ColumnDefs.Where(c => c.Id == _ids.Column).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
                var other = new ColumnDef(table.Id, EcrCode.Create(old), Text("Second permit"), 2, CellDataType.Lookup);
                other.SetLookup(_ids.Registry);
                db.ColumnDefs.Add(other);
                await db.SaveChangesAsync().ConfigureAwait(false);
                _newColumn = other.Id;
            }

            db.ColumnRenames.Add(new ColumnRename(_ids.Column, column.Id));
            db.ColumnRenameProjects.Add(new ColumnRenameProject(_ids.Column, column.Id, renamedByThisProject ? Document.ProjectId : int.MaxValue));
            db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(Document.ProjectId, Document.TemplateId, Document.PeriodKey.Value, version.Id));
            await db.SaveChangesAsync().ConfigureAwait(false);
            await RunAsync($"""
                UPDATE doc.TableInstance SET TableDefId = {table.Id} WHERE PeriodKey = {Document.PeriodKey.Value} AND Id = {Document.TableInstanceId};
                INSERT doc.ProjectTemplateVersion (ProjectId, TemplateId, FromPeriodKey, TemplateVersionId)
                SELECT {Document.ProjectId}, {Document.TemplateId}, {_before.PeriodKey.Value}, {Document.TemplateVersionId}
                 WHERE NOT EXISTS (SELECT 1 FROM doc.ProjectTemplateVersion WHERE ProjectId = {Document.ProjectId} AND TemplateVersionId = {Document.TemplateVersionId});
                UPDATE doc.ProjectTemplate SET CurrentTemplateVersionId = {version.Id} WHERE ProjectId = {Document.ProjectId} AND TemplateId = {Document.TemplateId};
                UPDATE doc.Project SET TemplateVersionId = {version.Id} WHERE Id = {Document.ProjectId};
                """).ConfigureAwait(false);
            _moved = (table.Id, column.Id);
        }

        /// <summary>Maintains the permits, and is denied one thing of the documents: a sheet, a table, a column, the month before, the registry.</summary>
        public async Task<string> LimitedUserAsync(string limit)
        {
            var name = await UserAsync(["Registry.View", "Registry.EditData"], project: false).ConfigureAwait(false);
            await using var db = _sql.CreateContext();
            var user = await db.Users.SingleAsync(u => u.UserName == name).ConfigureAwait(false);
            var role = new Role(EcrCode.Create($"MTL_{Guid.NewGuid():N}"), Text("Documents"));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            var assignment = new RoleAssignment(role.Id, user.Id, null);
            db.RoleAssignments.Add(assignment);
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, Document.ProjectId, GrantLevel.Read));
            (ResourceKind Kind, int Id)? denied = limit switch
            {
                "sheet" => (ResourceKind.Sheet, Document.SheetDefId),
                "table" => (ResourceKind.Table, Document.TableDefId),
                "column" => (ResourceKind.Column, _ids.Column),
                "registry" => (ResourceKind.Registry, _ids.Registry),
                _ => null,
            };
            if (denied is { } resource)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, resource.Kind, resource.Id, GrantLevel.Read, isDeny: true));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            if (limit is "month" or "registry")
            {
                var scope = RoleAssignmentScope.Create([Document.ProjectId], null, limit == "month" ? Document.PeriodKey : null, null).ToJson();
                await RunAsync($"UPDATE sec.RoleAssignment SET ScopeJson = {scope} WHERE Id = {assignment.Id}").ConfigureAwait(false);
            }

            return name;
        }

        public async Task<int> OtherRegistryAsync()
        {
            await using var db = _sql.CreateContext();
            var other = new RegistryDef(EcrCode.Create($"OTH{Guid.NewGuid():N}"[..20].ToUpperInvariant()), Text("Other"), isTemporal: false);
            db.RegistryDefs.Add(other);
            await db.SaveChangesAsync().ConfigureAwait(false);
            return other.Id;
        }

        /// <summary>Fifty versions of the template with the same codes, and documents with five header values each.</summary>
        public async Task GrowAsync(int versions, int documents)
        {
            await using var db = _sql.CreateContext();
            db.Database.SetCommandTimeout(180);
            await db.Database.ExecuteSqlAsync($"""
                DECLARE @n TABLE (N int NOT NULL PRIMARY KEY);
                INSERT @n (N) SELECT TOP ({Math.Max(versions, documents)}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
                DECLARE @v TABLE (Id int NOT NULL PRIMARY KEY);
                INSERT cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId)
                OUTPUT inserted.Id INTO @v (Id)
                SELECT v.TemplateId, CONCAT(N'9.', n.N, N'.0'), v.Status, v.CreatedAt, v.CreatedByUserId
                  FROM cfg.TemplateVersion AS v CROSS JOIN @n AS n WHERE v.Id = {Document.TemplateVersionId} AND n.N <= {versions};
                INSERT cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal)
                SELECT v.Id, s.Code, s.NameL10n, s.Ordinal FROM cfg.SheetDef AS s CROSS JOIN @v AS v WHERE s.Id = {Document.SheetDefId};
                INSERT cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
                SELECT s.Id, t.Code, t.NameL10n, t.Ordinal, t.LayoutKind, t.RowMode
                  FROM cfg.TableDef AS t JOIN @v AS v ON 1 = 1 JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id WHERE t.Id = {Document.TableDefId};
                INSERT cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId)
                SELECT t.Id, c.Code, c.HeaderL10n, c.Ordinal, c.DataType, c.LookupRegistryDefId
                  FROM cfg.ColumnDef AS c JOIN @v AS v ON 1 = 1 JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id
                 WHERE c.TableDefId = {Document.TableDefId};
                INSERT @v (Id) VALUES ({Document.TemplateVersionId});
                INSERT cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType, LookupRegistryDefId)
                SELECT v.Id, CONCAT(N'EXTRA', n.N), f.LabelL10n, 10 + n.N, f.DataType, f.LookupRegistryDefId
                  FROM cfg.HeaderFieldDef AS f CROSS JOIN @v AS v CROSS JOIN @n AS n WHERE f.Id = {_ids.HeaderField} AND n.N <= 5;
                DECLARE @d TABLE (Id bigint NOT NULL PRIMARY KEY);
                INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                OUTPUT inserted.Id INTO @d (Id)
                SELECT d.ProjectId, CONCAT(LEFT(d.BusinessKey, 40), N'-', n.N), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
                  FROM doc.Document AS d CROSS JOIN @n AS n WHERE d.Id = {Document.DocumentId} AND n.N <= {documents};
                INSERT doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueString)
                SELECT d.Id, f.Id, N'Value of a header field' FROM @d AS d CROSS JOIN cfg.HeaderFieldDef AS f
                 WHERE f.TemplateVersionId = {Document.TemplateVersionId} AND f.Code LIKE N'EXTRA%';
                """).ConfigureAwait(false);
        }

        /// <summary>Other projects, each with one month and one document. Drafts: the search asks only whether a project is archived, and the period job leaves them alone.</summary>
        public Task AddOtherProjectsAsync(int count)
            => RunAsync($"""
                DECLARE @p TABLE (Id int NOT NULL PRIMARY KEY);
                INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TimeZoneId, TemplateVersionId, PeriodKind, PeriodPolicyId, Status)
                OUTPUT inserted.Id INTO @p (Id)
                SELECT CONCAT(LEFT(p.Code, 50), N'-', n.N), p.NameL10n, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.TemplateVersionId, p.PeriodKind, p.PeriodPolicyId, {(byte)ProjectStatus.Draft}
                  FROM doc.Project AS p CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS n
                 WHERE p.Id = {Document.ProjectId};
                INSERT doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, StateChangedAt, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt)
                SELECT p.Id, r.PeriodKey, r.Sequence, r.PeriodStart, r.PeriodEnd, r.State, r.StateChangedAt, r.ComputedOpenAt, r.ComputedGraceAt, r.ComputedCloseAt
                  FROM doc.Period AS r CROSS JOIN @p AS p WHERE r.ProjectId = {Document.ProjectId} AND r.PeriodKey = {Document.PeriodKey.Value};
                INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                SELECT p.Id, d.BusinessKey, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
                  FROM doc.Document AS d CROSS JOIN @p AS p WHERE d.Id = {Document.DocumentId};
                """);

        /// <summary>Removes what <see cref="AddOtherProjectsAsync"/> added.</summary>
        public Task RemoveOtherProjectsAsync()
            => RunAsync($"""
                DECLARE @p TABLE (Id int NOT NULL PRIMARY KEY);
                INSERT @p (Id)
                SELECT o.Id FROM doc.Project AS p JOIN doc.Project AS o ON o.Id <> p.Id AND CHARINDEX(CONCAT(LEFT(p.Code, 50), N'-'), o.Code) = 1
                 WHERE p.Id = {Document.ProjectId};
                DELETE FROM doc.Document WHERE ProjectId IN (SELECT p.Id FROM @p AS p);
                DELETE FROM doc.Period WHERE ProjectId IN (SELECT p.Id FROM @p AS p);
                DELETE FROM doc.Project WHERE Id IN (SELECT p.Id FROM @p AS p);
                """);

        /// <summary>
        /// Documents of another project, each with the permit in its header and three texts, and then one more document of ours: they lie between our first and our last.
        /// </summary>
        public async Task AddForeignDocumentsBetweenAsync(int count, long permit)
        {
            await using var db = _sql.CreateContext();
            db.Database.SetCommandTimeout(180);
            await db.Database.ExecuteSqlAsync($"""
                DECLARE @code nvarchar(100) = (SELECT CONCAT(LEFT(p.Code, 50), N'-FOREIGN') FROM doc.Project AS p WHERE p.Id = {Document.ProjectId});
                IF NOT EXISTS (SELECT 1 FROM doc.Project WHERE Code = @code)
                    INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TimeZoneId, TemplateVersionId, PeriodKind, PeriodPolicyId, Status)
                    SELECT @code, p.NameL10n, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.TemplateVersionId, p.PeriodKind, p.PeriodPolicyId, {(byte)ProjectStatus.Draft}
                      FROM doc.Project AS p WHERE p.Id = {Document.ProjectId};
                INSERT cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType, LookupRegistryDefId)
                SELECT f.TemplateVersionId, CONCAT(N'FOREIGN', n.N), f.LabelL10n, 20 + n.N, f.DataType, f.LookupRegistryDefId
                  FROM cfg.HeaderFieldDef AS f CROSS JOIN (VALUES (1), (2), (3)) AS n (N)
                 WHERE f.Id = {_ids.HeaderField} AND NOT EXISTS (SELECT 1 FROM cfg.HeaderFieldDef AS x WHERE x.TemplateVersionId = f.TemplateVersionId AND x.Code = N'FOREIGN1');
                DECLARE @d TABLE (Id bigint NOT NULL PRIMARY KEY);
                INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                OUTPUT inserted.Id INTO @d (Id)
                SELECT p.Id, CONCAT(N'FOREIGN-', {count}, N'-', n.N), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
                  FROM doc.Document AS d JOIN doc.Project AS p ON p.Code = @code
                 CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                 WHERE d.Id = {Document.DocumentId};
                INSERT doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId, ValueString)
                SELECT d.Id, f.Id, CASE WHEN f.Id = {_ids.HeaderField} THEN {permit} END, CASE WHEN f.Id <> {_ids.HeaderField} THEN N'Value of a header field' END
                  FROM @d AS d CROSS JOIN cfg.HeaderFieldDef AS f
                 WHERE f.Id = {_ids.HeaderField} OR (f.TemplateVersionId = {Document.TemplateVersionId} AND f.Code LIKE N'FOREIGN%') ORDER BY d.Id, f.Id;
                INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                SELECT d.ProjectId, CONCAT(N'OURS-AFTER-', {count}), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
                  FROM doc.Document AS d WHERE d.Id = {Document.DocumentId};
                """).ConfigureAwait(false);
        }

        /// <summary>Removes the foreign documents of <see cref="AddForeignDocumentsBetweenAsync"/> and their project.</summary>
        public Task RemoveForeignDocumentsAsync()
            => RunAsync($"""
                DECLARE @p int = (SELECT o.Id FROM doc.Project AS p JOIN doc.Project AS o ON o.Code = CONCAT(LEFT(p.Code, 50), N'-FOREIGN') WHERE p.Id = {Document.ProjectId});
                DELETE h FROM doc.DocumentHeaderValue AS h JOIN doc.Document AS d ON d.Id = h.DocumentId WHERE d.ProjectId = @p;
                DELETE FROM doc.Document WHERE ProjectId = @p;
                DELETE FROM doc.Project WHERE Id = @p;
                """);

        private Task CloseAsync(int period)
            => RunAsync($"""
                UPDATE doc.Period SET State = {(byte)PeriodState.Closed}, ComputedGraceAt = '2000-01-02', ComputedCloseAt = '2000-01-03'
                 WHERE ProjectId = {Document.ProjectId} AND PeriodKey = {period}
                """);

        private async Task RunAsync(FormattableString command)
        {
            await using var db = _sql.CreateContext();
            await db.Database.ExecuteSqlAsync(command).ConfigureAwait(false);
        }
    }
}
