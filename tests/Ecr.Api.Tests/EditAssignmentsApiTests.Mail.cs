// tests/Ecr.Api.Tests/EditAssignmentsApiTests.Mail.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>M9: the mails about a handover follow the visibility rule of the page.</summary>
public sealed partial class EditAssignmentsApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "M9")]
    public async Task A_new_handover_is_written_about_to_those_who_see_its_document()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var executor = await WithEmailAsync(s.Executor).ConfigureAwait(true);
        var other = await WithEmailAsync(s.OtherExecutor).ConfigureAwait(true);
        await DenyProjectAsync(s, s.OtherExecutor).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var owner = await SignedInAsync(app, s.Manager.UserName).ConfigureAwait(true);
        await HandOverToBothAsync(s, app, owner).ConfigureAwait(true);

        Assert.Equal(["edit.assigned"], await MailsToAsync(executor).ConfigureAwait(true));
        Assert.Empty(await MailsToAsync(other).ConfigureAwait(true));
    }

    [Theory]
    [InlineData("validate", "edit.validated")]
    [InlineData("return", "edit.returned")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "M9")]
    public async Task A_decision_is_written_about_to_those_who_still_see_the_document(string action, string mail)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var executor = await WithEmailAsync(s.Executor).ConfigureAwait(true);
        var other = await WithEmailAsync(s.OtherExecutor).ConfigureAwait(true);
        long id;
        string? version = null;
        using (var app = new EcrApiFactory(sql))
        {
            using var owner = await SignedInAsync(app, s.Manager.UserName).ConfigureAwait(true);
            id = await HandOverToBothAsync(s, app, owner).ConfigureAwait(true);
            foreach (var person in new[] { s.Executor, s.OtherExecutor })
            {
                using var client = await SignedInAsync(app, person.UserName).ConfigureAwait(true);
                var filled = await JsonAsync(
                    await client.PostAsync(ActionUri(s, id, "fill"), null).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
                version = filled.GetProperty("version").GetString();
            }
        }

        await DenyProjectAsync(s, s.OtherExecutor).ConfigureAwait(true);

        // Another node: its profiles are not those of the first one.
        using var fresh = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(fresh, s.Manager.UserName).ConfigureAwait(true);
        await JsonAsync(
            await manager.PostAsJsonAsync(ActionUri(s, id, action), new { reason = "Check the totals", baseVersion = version }).ConfigureAwait(true),
            HttpStatusCode.OK, fresh).ConfigureAwait(true);

        Assert.Equal(["edit.assigned", mail], await MailsToAsync(executor).ConfigureAwait(true));
        Assert.Equal(["edit.assigned"], await MailsToAsync(other).ConfigureAwait(true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "M9")]
    public async Task A_filled_handover_is_written_about_to_its_issuer_while_that_person_sees_it(bool denied)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var issuer = await WithEmailAsync(s.Manager).ConfigureAwait(true);
        long id;
        using (var app = new EcrApiFactory(sql))
        using (var owner = await SignedInAsync(app, s.Manager.UserName).ConfigureAwait(true))
        {
            var created = await JsonAsync(
                await owner.PostAsJsonAsync(ListUri(s), CreateBody(s, s.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
            id = created.GetProperty("id").GetInt64();
        }

        if (denied)
        {
            await DenyProjectAsync(s, s.Manager).ConfigureAwait(true);
        }

        using var fresh = new EcrApiFactory(sql);
        using var client = await SignedInAsync(fresh, s.Executor.UserName).ConfigureAwait(true);
        await JsonAsync(await client.PostAsync(ActionUri(s, id, "fill"), null).ConfigureAwait(true), HttpStatusCode.OK, fresh).ConfigureAwait(true);

        Assert.Equal(denied ? [] : ["edit.filled"], await MailsToAsync(issuer).ConfigureAwait(true));
    }

    private static async Task<long> HandOverToBothAsync(Scenario s, EcrApiFactory app, HttpClient owner)
    {
        var created = await JsonAsync(
            await owner.PostAsJsonAsync(
                ListUri(s),
                new { slice = new { sheetCode = s.SheetCode }, recipientUserIds = new[] { s.Executor.Id, s.OtherExecutor.Id }, isExclusive = true })
                .ConfigureAwait(false),
            HttpStatusCode.OK, app).ConfigureAwait(false);
        return created.GetProperty("id").GetInt64();
    }

    private async Task<string> WithEmailAsync(Person person)
    {
        var email = $"{person.UserName}@example.test";
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Users.Where(u => u.Id == person.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Email, email)).ConfigureAwait(false);
        return email;
    }

    private async Task DenyProjectAsync(Scenario s, Person person)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var projectId = await db.Documents.Where(d => d.Id == s.DocumentId).Select(d => d.ProjectId).SingleAsync().ConfigureAwait(false);
        var roleId = await db.RoleAssignments.Where(a => a.UserId == person.Id).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        await db.ResourceGrants.Where(g => g.RoleId == roleId && g.ResourceKind == ResourceKind.Project).ExecuteDeleteAsync().ConfigureAwait(false);
        db.ResourceGrants.Add(new ResourceGrant(roleId, ResourceKind.Project, projectId, GrantLevel.None, isDeny: true));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Codes of the mails queued for an address, the first one first.</summary>
    private async Task<List<string>> MailsToAsync(string email)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.NotificationOutbox.AsNoTracking()
            .Where(n => n.Recipients == email).OrderBy(n => n.Id).Select(n => n.EventCode).ToListAsync().ConfigureAwait(false);
    }
}
