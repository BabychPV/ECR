// tests/Ecr.Infrastructure.Tests/Jobs/OutboxFlushJobTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>✎ D-451: разове «відправити зараз» шле лише адресні листи (аркуша; ✎ етап 6 — переходу року), а не всю чергу.</summary>
public sealed class OutboxFlushJobTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-451")]
    public void Відправляє_лише_коди_адресних_листів()
    {
        // ⛔ Мутація: `FlushAsync(null)` (уся черга) — при недоступній пошті кожне подання витрачало б спробу чужих
        // подій (J1-01), і зведення збоїв ставали б `Failed` за хвилини. Тут — рівно два коди листів аркуша.
        // ✎ project-window етап 6: + «затверджено» (лист ставив задачу, а задача його не слала) і три листи переходу року.
        // ✎ етап 7, порція 2 (P2): + два листи архіву; (P7a) + чотири листи нічного перенесення.
        Assert.Equal(
            [
                SheetWorkflowNotifier.SubmittedEventCode, SheetWorkflowNotifier.ReturnedEventCode,
                SheetWorkflowNotifier.ApprovedEventCode, "project.rollover.created", "project.rollover.reminder",
                "project.rollover.unowned", "project.archive.notReady", "project.archive.archived",
                "archive.transfer.announced", "archive.transfer.done", "archive.transfer.deferred", "archive.transfer.failed",
                "archive.transfer.unarchived", "archive.transfer.restoreFailed", // ✎ P8a: повернення з архіву
                "archive.transfer.restoreAnnounced", "archive.transfer.restoreDeferred", // ✎ restore-tails: ніч повернення
                "archive.transfer.unarchivedWindowExtended", // ✎ restore-tails: вікно продовжено (П9)
                "archive.transfer.restoreRetrying", // ✎ restore-retry: збій, буде повтор наступної ночі
            ],
            OutboxFlushJob.EventCodes);
        Assert.True(typeof(IOutboxFlushJob).IsAssignableFrom(typeof(OutboxFlushJob)));
    }
}
