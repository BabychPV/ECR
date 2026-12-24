// tests/Ecr.Api.Tests/YearLayoutOpenAndEditSqlTests.ManualReaders.cs
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A manual mark kept in another month follows the column rule of the slice: the owner month has to be open to the reader.</summary>
public sealed partial class YearLayoutOpenAndEditSqlTests
{
    [Theory]
    [InlineData(Replaced.MonthColumn, Nov, true)]
    [InlineData(Replaced.MonthColumn, Dec, false)]
    [InlineData(Replaced.YearColumn, Jan, true)]
    [InlineData(Replaced.YearColumn, Dec, false)]
    public async Task A_mark_of_another_month_is_shown_only_to_a_reader_of_that_month(Replaced formula, int from, bool shown)
    {
        var (s, column) = await ArrangeFormulaAsync(Shape.Year, formula).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using (var author = await SignInAsync(app, s).ConfigureAwait(true))
            {
                var opened = (await OpenAsync(author, s, Dec).ConfigureAwait(true))[s.RowKey];
                await ExpectOkAsync(TypeOverAsync(author, s, Dec, opened, column, "50")).ConfigureAwait(true);
                await JobsDoneAsync(s).ConfigureAwait(true);
                Assert.Equal([OwnerOf(formula)], await MarkedMonthsAsync(s, column).ConfigureAwait(true));
                Assert.Equal("measured", await ShownReasonAsync(author, s, Dec, column).ConfigureAwait(true));
            }

            var reader = s with { UserName = await ReaderAsync(s, from, Dec).ConfigureAwait(true) };
            using var client = await SignInAsync(app, reader).ConfigureAwait(true);

            Assert.Equal(shown ? "measured" : null, await ShownReasonAsync(client, s, Dec, column).ConfigureAwait(true));
            Assert.Equal(shown ? 1 : 0, await ManualCountAsync(client, s, Dec).ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The row has the same key in every month. Two columns of it have marks: one kept in November, one in January. A reader from
    /// November on sees the first and not the second, in one answer.
    /// </summary>
    [Fact]
    public async Task Marks_of_one_row_key_in_an_open_and_a_closed_month_are_told_apart()
    {
        var (s, november) = await ArrangeFormulaAsync(Shape.Year, Replaced.MonthColumn).ConfigureAwait(true);
        var january = await AddYearFormulaAsync(s).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using (var author = await SignInAsync(app, s).ConfigureAwait(true))
            {
                foreach (var column in new[] { november, january })
                {
                    var opened = (await OpenAsync(author, s, Dec).ConfigureAwait(true))[s.RowKey];
                    await ExpectOkAsync(TypeOverAsync(author, s, Dec, opened, column, "50")).ConfigureAwait(true);
                    await JobsDoneAsync(s).ConfigureAwait(true);
                    Assert.Equal("measured", await ShownReasonAsync(author, s, Dec, column).ConfigureAwait(true));
                }

                Assert.Equal([Nov], await MarkedMonthsAsync(s, november).ConfigureAwait(true));
                Assert.Equal([Jan], await MarkedMonthsAsync(s, january).ConfigureAwait(true));
                Assert.Equal(2, await ManualCountAsync(author, s, Dec).ConfigureAwait(true));
            }

            var reader = s with { UserName = await ReaderAsync(s, Nov, Dec).ConfigureAwait(true) };
            using var client = await SignInAsync(app, reader).ConfigureAwait(true);

            Assert.Equal("measured", await ShownReasonAsync(client, s, Dec, november).ConfigureAwait(true));
            Assert.Null(await ShownReasonAsync(client, s, Dec, january).ConfigureAwait(true));
            Assert.Equal(1, await ManualCountAsync(client, s, Dec).ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The counter of «only rows with manual values»: it finds the marks the slice shows.</summary>
    private static async Task<int> ManualCountAsync(HttpClient client, Scenario s, int view)
    {
        var instance = await InstanceAsync(s, view).ConfigureAwait(false);
        using var answer = JsonDocument.Parse(await client.GetStringAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{instance}/manual-cells", UriKind.Relative)).ConfigureAwait(false));
        return answer.RootElement.GetProperty("count").GetInt32();
    }

    /// <summary>A reader of the project whose role covers only these months.</summary>
    private static async Task<string> ReaderAsync(Scenario s, int from, int to)
    {
        var name = $"yor_{Guid.NewGuid():N}"[..20];
        await using var db = s.Builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create(name.ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader of some months" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(RoleAssignmentScope.Create([s.Doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Read));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }
}
