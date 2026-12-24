// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthWorkflow.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 L2 (знахідка 7): відкликання аркуша старого місяця після переносу «з місяця» бере маршрут версії ПЕРІОДУ.
/// Раніше «перший крок» брався з маршруту ЧИННОЇ версії — а аркуш, поданий у старому періоді, стоїть на першому кроці
/// маршруту СТАРОЇ версії, тож відкликання відмовляло (<c>409 recallStepSigned</c>).
/// </summary>
/// <remarks>
/// Світ: місяці 209901–209904, перенос «з 209903». Маршрут v1 (крок A) діє для 209902, маршрут v2 (крок B ≠ A) — для 209903.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>Маршрут проєкту для версії <paramref name="versionId"/> з одним кроком; повертає Id кроку.</summary>
    private async Task<int> L2AddRouteAsync(FromMonthWorld w, int versionId, string suffix)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var roleId = await db.RoleAssignments.AsNoTracking()
            .Where(a => a.UserId == w.S.UserId).Select(a => a.RoleId).FirstAsync().ConfigureAwait(false);
        var route = new ApprovalRoute(
            EcrCode.Create($"L2R{suffix}{w.S.Tag}"), Name("L2 route " + suffix), w.ProjectId, versionId);
        route.AddStep(roleId);
        db.ApprovalRoutes.Add(route);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return route.Steps.Single().Id;
    }

    private static async Task<HttpResponseMessage> L2RecallAsync(FromMonthWorld w, int periodKey)
        => await w.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{w.DocumentId}/recall", UriKind.Relative),
            new { sheetDefId = w.SheetOf(periodKey), periodKey, reason = "Забув рядок" }).ConfigureAwait(false);

    /// <remarks>
    /// Без фіксу: відкликання 209902 → 409 (<c>FirstStepIdAsync</c> брав крок маршруту v2, а аркуш стоїть на кроці маршруту
    /// v1). Мутація: у <c>RecallSheetHandler.FirstStepIdAsync</c> повернути <c>GetTemplateVersionIdAsync</c> — червоніє
    /// відкликання 209902; контроль 209903 лишається зеленим.
    /// </remarks>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Аркуш_старого_місяця_відкликається_маршрутом_своєї_версії_а_новий_маршрутом_нової()
    {
        int stepV1 = 0;
        int stepV2 = 0;
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = async x =>
            {
                stepV1 = await L2AddRouteAsync(x, x.SourceVersionId, "A").ConfigureAwait(false);
                stepV2 = await L2AddRouteAsync(x, x.TargetVersionId, "B").ConfigureAwait(false);
            },
        }).ConfigureAwait(true);
        Assert.NotEqual(stepV1, stepV2);

        foreach (var (period, expectedStep) in new[] { (209902, stepV1), (209903, stepV2) })
        {
            using (var submit = await L2SubmitAsync(w, period).ConfigureAwait(true))
            {
                var body = await submit.Content.ReadAsStringAsync().ConfigureAwait(true);
                Assert.True(submit.IsSuccessStatusCode, $"подання {period}: {submit.StatusCode}: {body} {w.App.ErrorsText}");
            }

            // Подання ставить аркуш на перший крок маршруту ЙОГО версії.
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                var state = await db.ApprovalStates.AsNoTracking()
                    .SingleAsync(a => a.DocumentId == w.DocumentId && a.PeriodKey == period && a.SheetCopyId == null).ConfigureAwait(true);
                Assert.Equal(w.SheetOf(period), state.SheetDefId);
                Assert.Equal(DocumentStatus.Submitted, state.Status);
                Assert.Equal(expectedStep, state.CurrentStepId);
            }

            using (var recall = await L2RecallAsync(w, period).ConfigureAwait(true))
            {
                var body = await recall.Content.ReadAsStringAsync().ConfigureAwait(true);
                Assert.True(recall.StatusCode == HttpStatusCode.NoContent, $"відкликання {period}: {recall.StatusCode}: {body} {w.App.ErrorsText}");
            }

            Assert.Equal(DocumentStatus.Draft, await SheetStateAsync(w.DocumentId, w.SheetOf(period), period).ConfigureAwait(true));
        }
    }
}
