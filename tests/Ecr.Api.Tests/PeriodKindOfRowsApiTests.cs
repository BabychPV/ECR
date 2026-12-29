using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// J17: a row of a list names a period by its key, and 202602 is February or the second quarter. The mention, the change of a cell and the
/// approval event say which kind of periods the project of their document has.
/// </summary>
/// <remarks>Real HTTP and SQL.</remarks>
[Collection("SqlServer")]
public sealed class PeriodKindOfRowsApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Period-Kind-2026!";

    /// <param name="kind">Kind of the periods of the project.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "J17")]
    [InlineData(PeriodKind.Monthly)]
    [InlineData(PeriodKind.Quarterly)]
    public async Task A_row_of_a_list_carries_the_kind_of_its_period(PeriodKind kind)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202602).ConfigureAwait(true);
        var (userName, userId) = await UserAsync(document.ProjectId).ConfigureAwait(true);
        await using (var db = sql.CreateContext())
        {
            await db.Projects.Where(p => p.Id == document.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, kind)).ConfigureAwait(true);

            var table = (await db.TableDefs.SingleAsync(t => t.Id == document.TableDefId).ConfigureAwait(true)).Code;
            var message = new TableDiscussionMessage(document.DocumentId, table, 202602, userId, "J17", DateTime.UtcNow);
            db.TableDiscussionMessages.Add(message);
            await db.SaveChangesAsync().ConfigureAwait(true);
            db.TableDiscussionMentions.Add(new TableDiscussionMention(message.Id, userId, document.DocumentId, table));
            await db.SaveChangesAsync().ConfigureAwait(true);

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange
                    (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                VALUES (SYSUTCDATETIME(), 202602, {document.DocumentId}, {document.RowIds[0]}, N'R1', {document.ColumnDefIds[0]}, N'1', N'2', {userId}, N'UserEdit', 0);
                INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, ByUserId, At, Reason)
                VALUES ({document.DocumentId}, {document.SheetDefId}, 202602, 1, 2, 4, {userId}, SYSUTCDATETIME(), N'J17');
                """).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(true);
        Assert.True(login.IsSuccessStatusCode, $"Sign-in: {login.StatusCode}: {app.ErrorsText}");

        var window = string.Create(
            CultureInfo.InvariantCulture,
            $"from={DateTime.UtcNow.AddDays(-1):yyyy-MM-ddTHH:mm:ssZ}&to={DateTime.UtcNow.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}&documentId={document.DocumentId}");
        foreach (var path in new[]
                 {
                     "/api/v1/me/table-discussion-mentions", $"/api/v1/audit/cells?{window}", $"/api/v1/audit/workflow?{window}",
                 })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(true);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(response.IsSuccessStatusCode, $"{path}: {response.StatusCode}: {body}\n{app.ErrorsText}");
            using var answer = JsonDocument.Parse(body);
            var row = Assert.Single(answer.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(202602, row.GetProperty("periodKey").GetInt32());
            Assert.True(
                row.TryGetProperty("periodKind", out var named) && named.GetString() == kind.ToString(), $"{path}: no kind {kind} in {body}");
        }
    }

    private async Task<(string UserName, int UserId)> UserAsync(int projectId)
    {
        await using var db = sql.CreateContext();
        var userName = $"pk_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"PK_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Period kinds" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, "Security.ViewAudit"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Manage));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (userName, user.Id);
    }
}
