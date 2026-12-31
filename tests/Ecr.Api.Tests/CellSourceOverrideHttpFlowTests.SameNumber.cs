// tests/Ecr.Api.Tests/CellSourceOverrideHttpFlowTests.SameNumber.cs
using System.Globalization;
using System.Net;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Application.Security;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CellSourceOverrideHttpFlowTests
{
    /// <summary>
    /// A manual value that equals the value of PI goes back to PI, or is entered again with another reason: the number stays, the mark changes. Another
    /// person has changed the manual value meanwhile: their number must not lose its mark or get the reason of somebody else.
    /// </summary>
    /// <param name="back">Back to PI; otherwise the same number again.</param>
    /// <remarks>Mutation: count such a cell as unchanged - the save is accepted and the mark of the other person is changed.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b24-cell-noop")]
    public async Task The_mark_of_a_manual_value_is_not_changed_under_a_number_another_person_entered(bool back)
    {
        var s = await ArrangeAsync(rows: 1, bound: [0], stored: [0], forbidden: []).ConfigureAwait(true);
        var mine = await NewUserAsync(s, GrantLevel.Write, EditRules.OverrideFormulaPermission).ConfigureAwait(true);
        var theirs = await NewUserAsync(s, GrantLevel.Write, EditRules.OverrideFormulaPermission).ConfigureAwait(true);
        var between = new BeforeTheWrite();
        using var app = new EcrApiFactory(sql) { ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(o => o.AddInterceptors(between)) };
        using var me = await SignInAsync(app, mine).ConfigureAwait(true);
        using var other = await SignInAsync(app, theirs).ConfigureAwait(true);
        var row = s.RowKeys[0];
        var same = StoredPi.ToString(CultureInfo.InvariantCulture);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(me, s, row, same, "first", await VersionAsync(me, s, row).ConfigureAwait(true)))
            .ConfigureAwait(true);
        var seen = await VersionAsync(me, s, row).ConfigureAwait(true);
        between.Arm(() => ExpectAsync(app, HttpStatusCode.OK, PatchAsync(other, s, row, "300", "theirs", seen)));

        await ExpectAsync(app, HttpStatusCode.Conflict, PatchAsync(me, s, row, back ? null : same, back ? null : "again", seen)).ConfigureAwait(true);

        Assert.True(between.Done);
        Assert.Equal(300m, await StoredAsync(s, row).ConfigureAwait(true));
        await using var db = s.Builder.CreateContext();
        var reasons = await db.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.PeriodKeyValue == s.PeriodKey && o.TableRowId == s.Document.RowIds[0]).Select(o => o.Reason).ToListAsync().ConfigureAwait(true);
        Assert.Equal(["theirs"], reasons);
    }
}
