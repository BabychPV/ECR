// tests/Ecr.Api.Tests/CellSourceOverrideHttpFlowTests.SameNumber.cs
using System.Globalization;
using System.Net;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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

    /// <summary>
    /// A number that does not change, typed with a reason: the mark is new, so it stands in the journal with its reason, and another person is told who it was.
    /// </summary>
    /// <param name="first">The first manual value, equal to the value of PI; otherwise the same manual value with another reason.</param>
    /// <remarks>Mutation: skip every cell with an unchanged number in the journal - no line, and the notice names nobody.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b24-cell-noop")]
    public async Task The_same_number_with_a_reason_has_a_line_in_the_journal_and_an_author(bool first)
    {
        var s = await ArrangeAsync(rows: 1, bound: [0], stored: [0], forbidden: []).ConfigureAwait(true);
        var mine = await NewUserAsync(s, GrantLevel.Write, EditRules.OverrideFormulaPermission).ConfigureAwait(true);
        var theirs = await NewUserAsync(s, GrantLevel.Write, EditRules.OverrideFormulaPermission).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var me = await SignInAsync(app, mine).ConfigureAwait(true);
        using var other = await SignInAsync(app, theirs).ConfigureAwait(true);
        var row = s.RowKeys[0];
        var same = StoredPi.ToString(CultureInfo.InvariantCulture);
        if (first)
        {
            // The collection has put the value of PI into the cell.
            await using var collected = s.Builder.CreateContext();
            collected.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(s.PeriodKey), s.Document.RowIds[0], s.ColumnId), s.Document.TableDefId, new CellValueData { ValueNumeric = StoredPi }));
            await collected.SaveChangesAsync().ConfigureAwait(true);
        }
        else
        {
            await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(me, s, row, same, "first", await VersionAsync(me, s, row).ConfigureAwait(true)))
                .ConfigureAwait(true);
        }

        await using var db = s.Builder.CreateContext();
        var sheet = await db.TableDefs.Where(t => t.Id == s.Document.TableDefId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(true);
        var changes = $"/api/v1/documents/{s.Document.DocumentId}/sheets/{sheet}/changes?periodKey={s.PeriodKey}";
        var before = Json(await ExpectAsync(app, HttpStatusCode.OK, other.GetAsync(new Uri(changes, UriKind.Relative))).ConfigureAwait(true));

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(me, s, row, same, "again", await VersionAsync(me, s, row).ConfigureAwait(true)))
            .ConfigureAwait(true);

        var reasons = await db.Database.SqlQuery<string>(
            $"""
            SELECT Reason AS Value FROM aud.CellChange
             WHERE DocumentId = {s.Document.DocumentId} AND ColumnDefId = {s.ColumnId} AND RowKey = {row} AND Origin = N'SourceOverride'
             ORDER BY Id
            """).ToListAsync().ConfigureAwait(true);
        Assert.Equal(first ? ["again"] : ["first", "again"], reasons);
        var since = Uri.EscapeDataString(before.GetProperty("marker").GetString()!);
        var told = Json(await ExpectAsync(app, HttpStatusCode.OK, other.GetAsync(new Uri($"{changes}&since={since}", UriKind.Relative))).ConfigureAwait(true));
        Assert.True(told.GetProperty("changed").GetBoolean(), told.ToString());
        Assert.Equal(mine, told.GetProperty("lastChangedBy").GetString());
    }
}
