using System.Net.Http.Json;
using Ecr.Application.Registries.Flert;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The list of the gas components (molar masses) is edited in the general editor of registries, which asks nothing about approved months. An
/// approved month keeps its number all the same and is marked; opened again, it takes the new value.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task A_gas_component_changed_under_an_approved_month_is_saved_and_the_month_keeps_its_number_and_is_marked()
    {
        var s = await ArrangeAsync(209910, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);
        var (registry, entryId) = await AddFactorAsync(s).ConfigureAwait(true);

        // One registry holds a role: the test takes it over and gives it back.
        await using var roles = s.Builder.CreateContext();
        var previous = await roles.RegistryDefs.Where(d => d.SystemRole == FlertCompositionSchema.ComponentRole)
            .Select(d => d.Code).SingleOrDefaultAsync().ConfigureAwait(true);
        await MoveComponentRoleAsync(previous, registry).ConfigureAwait(true);
        try
        {
            using var app = new EcrApiFactory(sql);
            var u = await SignInAllAsync(app, s).ConfigureAwait(true);

            // Value 4, component value 2: the approved number is 8. With 3 it would be 12.
            var m = await CreateScriptVersionAsync(u.Author, "GC").ConfigureAwait(true);
            await SaveTextAsync(
                    u.Author, m,
                    $"rows from {b.TableCode};\nvar mass = REGFIELD(REGFIND(\"{registry}\", \"C1\"), \"FACTOR\");\noutput OUT_B : t = row.{b.ValueColumn} * mass;")
                .ConfigureAwait(true);
            await AddGoldenAsync(u.Author, m, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":8}""").ConfigureAwait(true);
            await PublishAsync(u.Publisher, m).ConfigureAwait(true);
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
            Assert.Equal(8m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

            // The other sheet stays a draft, so the month is still calculated.
            await ApproveSecondSheetAsync(s, b).ConfigureAwait(true);
            var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
                .ConfigureAwait(true);
            Assert.Empty(await StaleMonthsAsync(admin, s).ConfigureAwait(true));

            // The general editor saves it; it has no question and no refusal.
            using var keeper = await SignInAsync(app, ["Registry.View", "Registry.EditData"], s, grant: null).ConfigureAwait(true);
            await ChangeFactorAsync(keeper, registry, entryId, "3").ConfigureAwait(true);
            await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

            // The answer of the calculation status is kept for a few seconds.
            await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true);
            var stale = await StaleMonthsAsync(admin, s).ConfigureAwait(true);
            Assert.Equal(8m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));
            Assert.True(
                stale.Exists(month => month.StartsWith($"{s.PeriodKey}:", StringComparison.Ordinal)),
                $"A gas component was changed from 2 to 3 after the approval and nothing says so: marked months: [{string.Join(", ", stale)}]. {app.ErrorsText}");

            // The control: the change does reach the number once the month is opened again.
            using var approver = await SignInAsync(app, ["Document.View", "Document.Reopen"], s, GrantLevel.Approve).ConfigureAwait(true);
            using var returned = await approver.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Document.DocumentId}/reopen", UriKind.Relative),
                new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, reason = "correction" }).ConfigureAwait(true);
            Assert.True(returned.IsSuccessStatusCode, await returned.Content.ReadAsStringAsync().ConfigureAwait(true));
            await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
            Assert.Equal(12m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));
        }
        finally
        {
            await MoveComponentRoleAsync(registry, previous).ConfigureAwait(true);
        }

        async Task MoveComponentRoleAsync(string? from, string? to)
        {
            await roles.RegistryDefs.Where(d => d.Code == from)
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.SystemRole, (string?)null)).ConfigureAwait(false);
            await roles.RegistryDefs.Where(d => d.Code == to)
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.SystemRole, FlertCompositionSchema.ComponentRole)).ConfigureAwait(false);
        }
    }
}
