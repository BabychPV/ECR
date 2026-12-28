using System.Net;
using Ecr.Domain.Entities.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F313: the page of the year marks a row added after the approval, because the totals of the approved month leave it out; a file of the same
/// numbers says so too, or nobody can explain its sums.
/// </summary>
public sealed partial class MonthMirrorLateRowsTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F313")]
    [InlineData("xlsx", "This row was added after the period of this file was approved")]
    [InlineData("csv", "This row was added after the period of this file was approved")]
    [InlineData("json", "\"addedAfterApproval\":true")]
    public Task A_file_of_the_year_marks_the_rows_added_after_the_approval(string format, string mark)
        => OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                Assert.DoesNotContain(mark, await ExportedAsync(app, client, s, format).ConfigureAwait(true), StringComparison.Ordinal);

                await ExpectAsync(
                    app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "3"), ("M10", "5"))).ConfigureAwait(true);
                Assert.Contains(mark, await ExportedAsync(app, client, s, format).ConfigureAwait(true), StringComparison.Ordinal);

                // Approved again with the row, the month counts it.
                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 1)).ConfigureAwait(true);
                Assert.DoesNotContain(mark, await ExportedAsync(app, client, s, format).ConfigureAwait(true), StringComparison.Ordinal);
            },
            beforeStart: async s =>
            {
                await using var db = s.Builder.CreateContext();
                var role = await db.RoleAssignments
                    .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName)).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
                db.RolePermissions.Add(new RolePermission(role, "Document.Export"));
                await db.SaveChangesAsync().ConfigureAwait(false);
            });
}
