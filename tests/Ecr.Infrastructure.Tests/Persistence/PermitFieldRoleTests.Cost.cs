// tests/Ecr.Infrastructure.Tests/Persistence/PermitFieldRoleTests.Cost.cs
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>integ-permit-field-roles, AC-P: what a publication costs that moves the end date of all permits to another field.</summary>
public sealed partial class PermitFieldRoleTests
{
    /// <summary>
    /// The dearest publication: the periods of all permits are read before and after, and they differ. Mutation: read the windows once
    /// per permit in <c>PermitTypeStore.ReadReportWindowsAsync</c> - the number of commands grows.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Publication_that_moves_a_date_asks_as_often_for_1000_permits_as_for_one()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        await PublishAsync(h, await DraftWithAsync(h, HeaderField("Extended", "Date")));
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(new CreatePermitRequest(TypeCode, "R-1", "North", Issued, From, To, Flags), default);
        await using var update = await h.NextRequestAsync();
        await update.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(permit.RowVersion, "R-1", "North", Issued, From, To, new DateOnly(2026, 9, 30), Flags), default);
        await using var activate = await h.NextRequestAsync();
        await activate.ActivatePermit.HandleAsync(permit.Id, default);
        await using var read = await h.NextRequestAsync();
        var header = (await read.Get.HandleAsync(TypeCode, default)).HeaderFields;
        var usual = header.Single(f => f.SystemRole == "permit.actualEnd").Code;
        var subject = await StreamAsync(header.Single(f => f.SystemRole == "report.form300").Code);
        await using var db = sql.CreateContext();
        await db.CalcSubjectPeriods.Where(p => p.CalcSubjectId == subject)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, CalcSubjectPeriodStatus.Open));

        // There and back once: the plans exist before anything is counted.
        await MoveEndDateAsync(h, "Extended");
        await MoveEndDateAsync(h, usual);
        var one = await MoveEndDateAsync(h, "Extended");
        (int Commands, long Pages) quarter, thousand;
        int removed;
        try
        {
            await AddPermitsAsync(permit.Id, 249, "A");
            quarter = await MoveEndDateAsync(h, usual);
            await AddPermitsAsync(permit.Id, 750, "B");
            thousand = await MoveEndDateAsync(h, "Extended");
        }
        finally
        {
            // The database is shared: left here they fill the first page of every list of permits.
            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync();
            removed = await PermitClones.RemoveAsync(connection, permit.Id, "A" + _tag) + await PermitClones.RemoveAsync(connection, permit.Id, "B" + _tag);
        }

        Assert.Equal(999, removed);
        output.WriteLine($"publish: commands {one.Commands}/{quarter.Commands}/{thousand.Commands}, pages {one.Pages}/{quarter.Pages}/{thousand.Pages}");
        Assert.Equal((one.Commands, one.Commands), (quarter.Commands, thousand.Commands));
        Assert.True(PermitClones.InProportion(one.Pages, quarter.Pages, thousand.Pages), $"pages: {one.Pages}, {quarter.Pages}, {thousand.Pages}");
    }

    private async Task AddPermitsAsync(long permitId, int count, string tag)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await PermitClones.AddAsync(connection, null, permitId, count, tag + _tag);
    }

    /// <summary>Publishes the type with the role of the end date on the given field; counts this one publication.</summary>
    private async Task<(int Commands, long Pages)> MoveEndDateAsync(PermitHarness h, string field)
    {
        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(TypeCode, Request(opened, WithRole(opened.HeaderFields, "permit.actualEnd", field)), default);

        var counter = new DbCommandCounter();
        await using var publish = await PermitHarness.CreateAsync(sql, h.Permissions, h.UserId, counter);
        await publish.Db.Database.OpenConnectionAsync();
        var connection = (SqlConnection)publish.Db.Database.GetDbConnection();
        var before = await PermitClones.PagesAsync(connection);
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("the end date moves", draft.RowVersion), default);
        var pages = await PermitClones.PagesAsync(connection) - before;
        Assert.Contains($"{field}=permit.actualEnd", await StoredHeaderAsync());
        return (counter.Tally.Snapshot().Total, pages);
    }
}
