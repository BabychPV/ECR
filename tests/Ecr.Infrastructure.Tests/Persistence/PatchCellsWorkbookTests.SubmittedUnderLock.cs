using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// P-1201-SUBMIT-LOCK: аркуш подано МІЖ рішенням зрізу і блокуванням застосування книги — відмова
/// <c>DocumentSubmitted</c>, нічого не записано (і погоджувачеві: повторної перевірки «чия черга» більше немає).
/// </summary>
/// <remarks>⛔ Мутація: у <c>EnsureWorkbookSheetsEditableAsync</c> прибрати <c>CheckSheetStatus</c> — книга записана, червоне.</remarks>
public sealed partial class PatchCellsWorkbookTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "P-1201-SUBMIT-LOCK")]
    public async Task Аркуш_поданий_під_блокуванням_відхиляє_книгу_навіть_погоджувачу()
    {
        var world = await ArrangeAsync([2, 2]);
        var requests = Requests(world, await VersionsAsync(world));
        var before = await SnapshotAsync(world);
        var approver = new AccessBuilder { UserId = 1 }
            .Permission("Registry.View")
            .Permission("Document.View")
            .Grant(ResourceKind.Project, world.Doc.ProjectId, GrantLevel.Approve)
            .Build();

        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => RunWorkbookAsync(world, approver, requests, gate: inner => new SubmittedGate(inner)));

        Assert.Equal(nameof(EditDenyReason.DocumentSubmitted), error.Details!["reason"]?.ToString());
        await AssertNothingWrittenAsync(world, before, bumpedRowKey: null);
    }

    /// <summary>Справжнє блокування, але стан аркуша під ним — «подано».</summary>
    private sealed class SubmittedGate(ISheetEditGate inner) : ISheetEditGate
    {
        public async Task<DocumentStatus> EnterEditAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        {
            await inner.EnterEditAsync(documentId, sheetDefId, periodKey, ct);
            return DocumentStatus.Submitted;
        }

        public async Task<DocumentStatus> EnterEditNoWaitAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        {
            await inner.EnterEditNoWaitAsync(documentId, sheetDefId, periodKey, ct);
            return DocumentStatus.Submitted;
        }

        public Task EnterSubmitAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
            => inner.EnterSubmitAsync(documentId, sheetDefId, periodKey, ct);

        public Task<int?> EnterStructureAsync(long documentId, bool exclusive, CancellationToken ct)
            => inner.EnterStructureAsync(documentId, exclusive, ct);

        public Task EnterHeaderAsync(long documentId, bool exclusive, CancellationToken ct)
            => inner.EnterHeaderAsync(documentId, exclusive, ct);
    }
}