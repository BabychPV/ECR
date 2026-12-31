// tests/Ecr.Api.Tests/MonthColumnRoutedWriteApiTests.StandIn.cs
using System.Net;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F384: a value that goes to another month of the document follows the same days and documents of a person in place of the owner.</summary>
public sealed partial class MonthColumnRoutedWriteApiTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task In_place_of_the_owner_a_value_goes_to_the_other_month_while_the_entry_lasts()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        try
        {
            var entry = await InPlaceOfOwnerAsync(s).ConfigureAwait(true);
            await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, Oct, ("M11", 111m))).ConfigureAwait(true);
            Assert.Equal([(202611, 111m)], await StoredAsync(s, "M11").ConfigureAwait(true));
            var row = (await GetSliceAsync(client, s, Oct).ConfigureAwait(true))
                .GetProperty("rows").EnumerateArray().First(r => r.GetProperty("rowKey").GetString() == s.RowKey);

            await using (var db = s.Builder.CreateContext())
            {
                var ended = await db.OwnerStandIns.SingleAsync(e => e.Id == entry).ConfigureAwait(true);
                ended.End(ended.OwnerUserId, DateTime.UtcNow);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            await ExpectAsync(app, HttpStatusCode.NotFound, PatchRowAsync(client, s, Oct, row, version: null, ("M11", 222m))).ConfigureAwait(true);
            Assert.Equal([(202611, 111m)], await StoredAsync(s, "M11").ConfigureAwait(true));
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.Projects.Where(p => p.Id == s.Doc.ProjectId)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.DocumentAccessMode, DocumentAccessMode.Legacy)).ConfigureAwait(true);
        }
    }

    /// <summary>The document gets an owner with the role of the person, the project shows documents to owners alone, and the person works in that document.</summary>
    private static async Task<int> InPlaceOfOwnerAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var person = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var role = await db.RoleAssignments.Where(a => a.UserId == person).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        var name = $"q17o_{Guid.NewGuid():N}"[..20];
        var owner = new User(name, name, AuthProvider.Local);
        owner.SetPassword("not-a-real-hash");
        db.Users.Add(owner);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RoleAssignments.Add(new RoleAssignment(role, owner.Id, null));
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var entry = OwnerStandIn.Create(
            s.Doc.ProjectId, owner.Id, person, new OwnerStandInTerms(today.AddDays(-1), today.AddDays(1), [s.Doc.DocumentId], MayApprove: false),
            owner.Id, today, DateTime.UtcNow);
        db.OwnerStandIns.Add(entry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Documents.Where(d => d.Id == s.Doc.DocumentId)
            .ExecuteUpdateAsync(d => d.SetProperty(x => x.CreatedByUserId, owner.Id)).ConfigureAwait(false);
        await db.Projects.Where(p => p.Id == s.Doc.ProjectId)
            .ExecuteUpdateAsync(p => p.SetProperty(x => x.DocumentAccessMode, DocumentAccessMode.OwnerScoped)).ConfigureAwait(false);
        return entry.Id;
    }
}
