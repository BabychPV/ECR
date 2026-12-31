// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.StandIn.cs
using System.Net;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F384: the permit of the header is changed and taken back by somebody who works in place of an owner, there and in their own document.</summary>
public sealed partial class DocumentPermitHistoryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task A_header_permit_is_added_and_undone_by_a_person_with_an_entry(bool inPlaceOfOwner)
    {
        var s = await ArrangeAsync(rowBase: null, GrantLevel.Submit).ConfigureAwait(true);
        var projectId = s.Document!.ProjectId;
        try
        {
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                var role = await db.RoleAssignments.Where(a => a.UserId == s.UserId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
                var name = $"prmo_{Guid.NewGuid():N}"[..20];
                var owner = new User(name, name, AuthProvider.Local);
                owner.SetPassword("not-a-real-hash");
                db.Users.Add(owner);
                await db.SaveChangesAsync().ConfigureAwait(true);
                db.RoleAssignments.Add(new RoleAssignment(role, owner.Id, null));
                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                db.OwnerStandIns.Add(OwnerStandIn.Create(
                    projectId, owner.Id, s.UserId, new OwnerStandInTerms(today.AddDays(-1), today.AddDays(1), DocumentIds: null, MayApprove: false),
                    owner.Id, today, DateTime.UtcNow));
                await db.SaveChangesAsync().ConfigureAwait(true);
                var creator = inPlaceOfOwner ? owner.Id : s.UserId;
                await db.Documents.Where(d => d.Id == s.DocumentId)
                    .ExecuteUpdateAsync(d => d.SetProperty(x => x.CreatedByUserId, creator)).ConfigureAwait(true);
                await db.Projects.Where(p => p.Id == projectId)
                    .ExecuteUpdateAsync(p => p.SetProperty(x => x.DocumentAccessMode, DocumentAccessMode.OwnerScoped)).ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var added = await AddHeaderAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);
            Assert.True(
                added.StatusCode == HttpStatusCode.OK, $"{added.StatusCode}: {await added.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
            Assert.Equal(1, await SegmentCountAsync(s).ConfigureAwait(true));

            var undone = await UndoHeaderAsync(client, s).ConfigureAwait(true);
            Assert.True(
                undone.StatusCode == HttpStatusCode.OK, $"{undone.StatusCode}: {await undone.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
            Assert.Equal(0, await SegmentCountAsync(s).ConfigureAwait(true));
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.Projects.Where(p => p.Id == projectId)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.DocumentAccessMode, DocumentAccessMode.Legacy)).ConfigureAwait(true);
        }
    }
}
