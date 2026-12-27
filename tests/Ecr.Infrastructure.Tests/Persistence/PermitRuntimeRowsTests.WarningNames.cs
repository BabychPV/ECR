// tests/Ecr.Infrastructure.Tests/Persistence/PermitRuntimeRowsTests.WarningNames.cs
using Ecr.Application.Errors;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class PermitRuntimeRowsTests
{
    /// <summary>
    /// The warning of "Update from permit" about approved months: a sheet the person may see is called by its name, another one stays
    /// a code; for a person with no right to either sheet the document is not there, and nothing is told about them.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(1, PeriodKind.Quarterly)]
    public async Task Refresh_names_in_the_warning_only_the_sheets_the_person_may_see(int hidden, PeriodKind kind = PeriodKind.Monthly)
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var limitColumn = scene.Sheet.Doc.ColumnDefIds[1];
        await using (var db = scene.NewContext())
        {
            await db.TableDefs.Where(t => t.Id == scene.Sheet.Doc.TableDefId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns));
            var february = new Period(scene.ProjectId, new PeriodKey(202602), 2, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28));
            february.AdvanceTo(PeriodState.Open, Now);
            db.Periods.Add(february);
            await db.SaveChangesAsync();
        }

        var own = scene.Sheet.Doc.SheetDefId;
        var reader = await AddReaderSheetAsync(scene, limitColumn);

        // 0 - both sheets are visible; 1 - the sheet that reads the column is hidden; 2 - both are hidden.
        int[] denied = hidden switch { 0 => [], 1 => [reader], _ => [own, reader] };
        var profile = await OpenPeriodProfileAsync(scene, denied);

        var expected = new List<string>();
        var secrets = new List<string>();
        await using (var db = scene.NewContext())
        {
            foreach (var id in new[] { own, reader })
            {
                var state = new ApprovalState(scene.DocumentId, id, 202602);
                state.Submit(profile.UserId, Now);
                state.Approve(profile.UserId, Now);
                db.ApprovalStates.Add(state);

                var sheet = await db.SheetDefs.Where(s => s.Id == id).Select(s => new { s.Code, s.NameL10n }).SingleAsync();
                var name = sheet.NameL10n.Get("en")!;
                Assert.NotEqual(sheet.Code, name);
                expected.Add($"{(denied.Contains(id) ? sheet.Code : name)}: {(kind == PeriodKind.Quarterly ? "Q2 2026" : "02.2026")}");
                secrets.AddRange([sheet.Code, name]);
            }

            await db.SaveChangesAsync();
            await db.Projects.Where(p => p.Id == scene.ProjectId).ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, kind));
        }

        await SetPermitLimitAsync(scene, scene.Permit.RowEntryIds[0], 99m);

        if (hidden == 2)
        {
            var refusal = await Assert.ThrowsAsync<NotFoundException>(() => HandleAsync(scene, profile, Jobs()));
            var told = refusal.Message + string.Join(' ', refusal.Details?.Values.Select(v => v?.ToString()) ?? []);
            Assert.All(secrets, secret => Assert.DoesNotContain(secret, told, StringComparison.Ordinal));
            return;
        }

        var result = await HandleAsync(scene, profile, Jobs());

        var warning = result.Warnings.Single(w => w.Code.EndsWith("approvedMonths", StringComparison.Ordinal));
        Assert.Equal(expected.Order(StringComparer.Ordinal), warning.Args!["months"].Split("; ").Order(StringComparer.Ordinal));
    }
}
