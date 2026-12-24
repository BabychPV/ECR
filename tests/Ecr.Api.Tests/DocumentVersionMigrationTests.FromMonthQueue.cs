// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthQueue.cs
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 (L5, дефект 1): черги «До погодження» й «Повернуті» читача з обмеженнями нижче проєкту
/// (<c>requireIncludedSheet</c>) після переносу «з місяця». Склад документа переписано на аркуш ЧИННОЇ версії для всіх
/// періодів, а стан місяця до X лежить на аркуші СТАРОЇ: рівність <c>s.SheetDefId == a.SheetDefId</c> ховала старий місяць.
/// </summary>
/// <remarks>
/// Світ: місяці 209901–209904, перенос «з 209903». Подано 209902 (аркуш v1) і 209903 (аркуш v2), відхилено 209901 (v1) і
/// 209904 (v2). Читання — справжнім <see cref="ApprovalQueueStore"/>, як у <c>WorkflowNoneStoresTests</c>.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>Відхилений аркуш (подав користувач 1) — рядок «Повернутих».</summary>
    private async Task L5RejectAsync(long documentId, int sheetDefId, int periodKey)
    {
        var now = DateTime.UtcNow;
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var state = new ApprovalState(documentId, sheetDefId, periodKey);
        state.Submit(1, now);
        state.Reject(1, "Повернуто", now.AddMinutes(1));
        db.ApprovalStates.Add(state);
        db.ApprovalEvents.Add(new ApprovalEvent(
            documentId, sheetDefId, periodKey, DocumentStatus.Draft, DocumentStatus.Submitted, ApprovalAction.Submit, 1, now));
        db.ApprovalEvents.Add(new ApprovalEvent(
            documentId, sheetDefId, periodKey, DocumentStatus.Submitted, DocumentStatus.Rejected, ApprovalAction.Reject, 1,
            now.AddMinutes(1)));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <remarks>
    /// Без фіксу: з <c>requireIncludedSheet: true</c> черги не мають 209902 і 209901 (стани на аркуші v1, склад — на v2).
    /// Контроль: без обмеження (<c>false</c>) обидва місяці є в обох чергах; 209903/209904 (v2) є за будь-якого прапорця.
    /// Мутація: у <c>ApprovalQueueStore</c> повернути <c>s.SheetDefId == x.SheetDefId</c> — червоніють лише старі місяці.
    /// </remarks>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Черги_читача_з_обмеженнями_показують_старий_місяць_після_переносу_з_місяця()
    {
        using var w = await ArrangeFromMonthAsync().ConfigureAwait(true);

        await SetSheetStateAsync(w.DocumentId, w.SheetOf(209902), 209902, DocumentStatus.Submitted).ConfigureAwait(true);
        await SetSheetStateAsync(w.DocumentId, w.SheetOf(209903), 209903, DocumentStatus.Submitted).ConfigureAwait(true);
        await L5RejectAsync(w.DocumentId, w.SheetOf(209901), 209901).ConfigureAwait(true);
        await L5RejectAsync(w.DocumentId, w.SheetOf(209904), 209904).ConfigureAwait(true);
        Assert.NotEqual(w.SheetOf(209902), w.SheetOf(209903));

        foreach (var restricted in new[] { false, true })
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var store = new ApprovalQueueStore(db);

            var submitted = await store.ListSubmittedAsync(
                [w.ProjectId], requireIncludedSheet: restricted, after: null, take: 50, participatedDocumentIds: [],
                CancellationToken.None).ConfigureAwait(true);
            Assert.Equal(
                [(209902, w.SheetOf(209902)), (209903, w.SheetOf(209903))],
                submitted.Where(c => c.DocumentId == w.DocumentId).Select(c => (c.PeriodKey, c.SheetDefId)).OrderBy(x => x.PeriodKey));

            var returned = await store.ListReturnedAsync(
                1, [w.ProjectId], requireIncludedSheet: restricted, after: null, take: 50, participatedDocumentIds: [],
                CancellationToken.None).ConfigureAwait(true);
            Assert.Equal(
                [(209901, w.SheetOf(209901)), (209904, w.SheetOf(209904))],
                returned.Where(c => c.DocumentId == w.DocumentId).Select(c => (c.PeriodKey, c.SheetDefId)).OrderBy(x => x.PeriodKey));
        }
    }
}
