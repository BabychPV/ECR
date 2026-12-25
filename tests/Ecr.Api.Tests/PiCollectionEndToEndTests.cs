// tests/Ecr.Api.Tests/PiCollectionEndToEndTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// D-462, наскрізно на справжній базі й справжньому контейнері: точки PI → збір → матеріалізація в комірку →
/// перерахунок методології → НОВИЙ <c>calc.CalculationResult</c>; виправлення значення в PI змінює результат,
/// видалення точки в PI — теж; незмінне повторне читання перерахунку не ставить; збір з увімкненим
/// <c>Collection:MonthColumnRouting</c> (Q-17) кладе значення в екземпляр-власник.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Справжнє все, крім двох речей. (1) Джерело — <see cref="FakePi"/> замість обох транспортів PI: точки в пам'яті,
/// які тест змінює між зборами. (2) Черга — записувач постановок: задачі (<c>ICollectionJob</c> →
/// <c>IMaterializeCollectedDataJob</c> → <c>IRecalculationJob</c>) тест виконує САМ, по черзі постановок, тими самими
/// реалізаціями з контейнера застосунку. Так ланцюг детермінований (без опитування фонового воркера), а кожна ланка —
/// та, що в проді: збирач, сховище, патчер, тригер перерахунку, оркестратор методологій.
/// </para>
/// <para>
/// Методологія-скрипт заводиться маршрутами API: <c>EMISSION = row.A × EF</c>, <c>EF = 2.5</c>; <c>A</c> —
/// колонка, яку пише інтеграція (згортка <c>Sum</c> точок атрибута за місяць).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class PiCollectionEndToEndTests(SqlServerFixture sql)
{
    private const string Password = "Pi-Collection-E2E-D462!";
    private const string Flow = "E1|Flow";
    private const string RoutingVariable = "ECR_Collection__MonthColumnRouting";

    /// <summary>
    /// ✎ recalc-window: мить тесту правила шаблону — проєкт 2026 ще не закінчився; набір зсувів (0, 190, 200) на цю мить
    /// закрив січень (31.01 + 200 днів = 19.08) і тримає жовтень відкритим (31.10 + 190 днів — у 2027-му).
    /// </summary>
    private static readonly DateTime RuleNow = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Mid = new(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime From = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <remarks>
    /// ⛔ МУТАЦІЙНІ ДОКАЗИ: прибрати видалення (<c>RemoveMissingAsync</c> нічого не робить) — третій результат
    /// лишається 20 замість 16.25; повернути безумовний <c>WHEN MATCHED</c> у MERGE — не міняє чисел (патчер і так
    /// не пише незмінне), але останнє твердження про незмінний CollectionRunId сирої точки червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-462")]
    public async Task Точки_PI_доходять_до_результату_методології_виправлення_і_видалення_в_PI_його_змінюють()
    {
        var pi = new FakePi();
        pi.Set(Flow, Mid, 1.5m);
        pi.Set(Flow, Mid.AddHours(6), 2.5m);

        var stand = await ArrangeAsync(pi, routing: false);
        using var app = stand.App;

        try
        {
            // 1. Перший збір: A = 1.5 + 2.5 = 4 → EMISSION = 4 × 2.5 = 10.
            await stand.CollectAsync(From, To);
            Assert.Equal(4m, await stand.CellAsync(stand.ColumnA));
            var first = await stand.EmissionAsync();
            Assert.Equal(10m, first.Value);

            // 2. Виправлення в PI заднім числом (у вікні): 2.5 → 6.5 ⇒ A = 8, EMISSION = 20, НОВИЙ прогін.
            pi.Set(Flow, Mid.AddHours(6), 6.5m);
            await stand.CollectAsync(From, To);
            Assert.Equal(8m, await stand.CellAsync(stand.ColumnA));
            var corrected = await stand.EmissionAsync();
            Assert.Equal(20m, corrected.Value);
            Assert.NotEqual(first.RunId, corrected.RunId);

            // 3. Точку 1.5 видалили в PI ⇒ сира точка зникає, A = 6.5, EMISSION = 16.25.
            pi.Remove(Flow, Mid);
            await stand.CollectAsync(From, To);
            Assert.Equal([Mid.AddHours(6)], await stand.RawTimestampsAsync());
            Assert.Equal(6.5m, await stand.CellAsync(stand.ColumnA));
            var afterDeletion = await stand.EmissionAsync();
            Assert.Equal(16.25m, afterDeletion.Value);

            // 4. Незмінне повторне читання: ні перезапису сирої точки, ні перерахунку.
            var rawRun = await stand.RawRunIdAsync(Mid.AddHours(6));
            var recalculations = stand.Enqueued<IRecalculationJob>();
            await stand.CollectAsync(From, To);
            Assert.Equal(recalculations, stand.Enqueued<IRecalculationJob>());
            Assert.Equal(rawRun, await stand.RawRunIdAsync(Mid.AddHours(6)));
            Assert.Equal(afterDeletion.RunId, (await stand.EmissionAsync()).RunId);

            // 5. ✎ D-462 (рішення власника продукту): в PI видалили ВСІ точки періоду. Успішна порожня відповідь
            //    видаляє наші точки шматка, комірку ОЧИЩЕНО (порожньо, не 0), перерахунок пройшов, старого числа
            //    в результатах більше немає.
            pi.Remove(Flow, Mid.AddHours(6));
            await stand.CollectAsync(From, To);
            Assert.Empty(await stand.RawTimestampsAsync());
            Assert.Null(await stand.CellAsync(stand.ColumnA));
            Assert.Equal(recalculations + 1, stand.Enqueued<IRecalculationJob>());
            Assert.DoesNotContain("16.25", await stand.ResultsBodyAsync(), StringComparison.Ordinal);

            // Очищене повторно не «очищується»: ні запису, ні перерахунку.
            await stand.CollectAsync(From, To);
            Assert.Equal(recalculations + 1, stand.Enqueued<IRecalculationJob>());
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// Правка людини в колонці інтеграції не перезаписується виправленням із PI, і перерахунку за ним немає.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-462")]
    public async Task Виправлення_в_PI_не_перезаписує_правку_людини()
    {
        var pi = new FakePi();
        pi.Set(Flow, Mid, 4m);

        var stand = await ArrangeAsync(pi, routing: false);
        using var app = stand.App;

        try
        {
            await stand.CollectAsync(From, To);
            Assert.Equal(10m, (await stand.EmissionAsync()).Value);

            await stand.HumanEditAsync(stand.ColumnACode, 100m);

            pi.Set(Flow, Mid, 7m);
            var recalculations = stand.Enqueued<IRecalculationJob>();
            await stand.CollectAsync(From, To);

            Assert.Equal(100m, await stand.CellAsync(stand.ColumnA));
            Assert.Equal(recalculations, stand.Enqueued<IRecalculationJob>());
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// fx-submitted-sheet-source-data (AC-1, human 21.12): a SUBMITTED sheet receives the latest PI values, its methodology
    /// recalculates, and the sheet stays submitted; a person's PATCH on it is still refused; an APPROVED sheet stays frozen.
    /// </summary>
    /// <remarks>
    /// ⛔ Red before the fix: after submission the cell stayed 4 and EMISSION stayed 10 from the first run (the integration
    /// write was refused with <c>DocumentSubmitted</c> and the job counted the sheet as locked).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Submitted_sheet_receives_pi_values_recalculates_and_stays_submitted()
    {
        var pi = new FakePi();
        pi.Set(Flow, Mid, 1.5m);
        pi.Set(Flow, Mid.AddHours(6), 2.5m);

        var stand = await ArrangeAsync(pi, routing: false);
        using var app = stand.App;

        try
        {
            await stand.CollectAsync(From, To);
            var first = await stand.EmissionAsync();
            Assert.Equal(10m, first.Value);

            // Submitted: the correction in PI reaches the cell and the methodology; the state does not change.
            await stand.SubmitSheetAsync();
            pi.Set(Flow, Mid.AddHours(6), 6.5m);
            await stand.CollectAsync(From, To);

            Assert.Equal(8m, await stand.CellAsync(stand.ColumnA));
            var refreshed = await stand.EmissionAsync();
            Assert.Equal(20m, refreshed.Value);
            Assert.NotEqual(first.RunId, refreshed.RunId);
            Assert.Equal(DocumentStatus.Submitted, await stand.SheetStatusAsync());

            // The history says what came and when, the journal of changes from which source.
            var (reason, by, sources) = await stand.SourceTraceAsync();
            Assert.Equal(["cells=1", "results=1"], reason);
            Assert.Equal([null, null], by);
            Assert.Equal([stand.SourceCode], sources);

            // Nothing new in the source: no new row in the history.
            await stand.CollectAsync(From, To);
            Assert.Equal(2, (await stand.SourceTraceAsync()).Reasons.Count);

            // A person still cannot edit the submitted sheet (P-1201-SUBMIT-LOCK).
            var human = await stand.HumanPatchAsync(stand.ColumnACode, 100m);
            var body = await human.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Forbidden, human.StatusCode);
            Assert.Contains("DocumentSubmitted", body, StringComparison.Ordinal);
            Assert.Equal(8m, await stand.CellAsync(stand.ColumnA));

            // The person who approves sees the submitted value, the present one and the source.
            var seen = await stand.ChangesSinceSubmissionAsync();
            var change = seen.Items.Single(i => i.ColumnDefId == stand.ColumnA);
            Assert.Equal((4m, 8m), (decimal.Parse(change.OldValue!, CultureInfo.InvariantCulture), decimal.Parse(change.NewValue!, CultureInfo.InvariantCulture)));
            Assert.Equal(stand.SourceCode, change.Source);
            Assert.Equal((seen.Items.Count, false), (seen.Totals!.Cells, seen.Totals.MoreCells));
            Assert.Equal(1, seen.Totals.ResultChanges);

            // Another value arrives between the list and the click: refused, with how many, and the sheet stays submitted.
            pi.Set(Flow, Mid.AddHours(6), 7.5m);
            await stand.CollectAsync(From, To);
            var stale = await stand.ApproveAsync(seen.Token);
            var refusal = await stale.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Contains("err.ECR-DOC-0409.changedSinceSeen", refusal, StringComparison.Ordinal);
            Assert.Equal(DocumentStatus.Submitted, await stand.SheetStatusAsync());

            // Read again: approved. From then on frozen - a new PI value does not reach the cell, no new run.
            var again = await stand.ChangesSinceSubmissionAsync();
            Assert.NotEqual(seen.Token, again.Token);

            // Only results of methodologies have changed since then, no cell of the sheet: refused too, with how many.
            await stand.NoteChangedResultsAsync(3);
            var unseen = await stand.ApproveAsync(again.Token);
            Assert.Equal(HttpStatusCode.Conflict, unseen.StatusCode);
            Assert.Contains("\"count\":\"3\"", await unseen.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            again = await stand.ChangesSinceSubmissionAsync();

            // A change of another sheet of the document has come since: the records of this one are counted again, but not while its lock
            // is held, where everybody who wants to write into the sheet waits. The mark (how many records there are, also of rows) is cheap and is
            // read around the count, and once more under the lock: only there does it hold until the commit.
            await stand.NoteChangeOfAnotherSheetAsync();
            HttpResponseMessage approved;
            var counted = new List<bool>();
            var marked = new List<bool>();
            using (new SqlClientCommandCounter(new CommandTally(), command =>
            {
                if (command.CommandText.Contains("aud.RowChange", StringComparison.Ordinal)
                    && command.CommandText.Contains("SELECT COUNT_BIG(*)", StringComparison.Ordinal))
                {
                    marked.Add(stand.SheetIsLocked());
                }
                else if (command.CommandText.Contains("@columns", StringComparison.Ordinal)
                    && command.CommandText.Contains("SELECT COUNT_BIG(*)", StringComparison.Ordinal))
                {
                    counted.Add(stand.SheetIsLocked());
                }

                return false;
            }))
            {
                approved = await stand.ApproveAsync(again.Token);
            }

            Assert.True(approved.IsSuccessStatusCode, await approved.Content.ReadAsStringAsync());
            Assert.Equal([false], counted);
            Assert.Equal([false, false, true], marked);
            var last = await stand.EmissionAsync();
            pi.Set(Flow, Mid.AddHours(6), 9.5m);
            await stand.CollectAsync(From, To);

            Assert.Equal(9m, await stand.CellAsync(stand.ColumnA));
            Assert.Equal(last.RunId, (await stand.EmissionAsync()).RunId);
            Assert.Null((await stand.ChangesSinceSubmissionAsync()).Token);
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// fx-submitted-sheet-source-data: a value a person entered by hand before submission is kept over PI on the submitted
    /// sheet (<c>ConflictKeptManual</c>), exactly as on an open sheet.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Submitted_sheet_keeps_a_manual_value_over_pi()
    {
        var pi = new FakePi();
        pi.Set(Flow, Mid, 4m);

        var stand = await ArrangeAsync(pi, routing: false);
        using var app = stand.App;

        try
        {
            await stand.CollectAsync(From, To);
            await stand.HumanEditAsync(stand.ColumnACode, 100m);
            await stand.SubmitSheetAsync();

            pi.Set(Flow, Mid, 7m);
            await stand.CollectAsync(From, To);

            Assert.Equal(100m, await stand.CellAsync(stand.ColumnA));
            Assert.Equal(DocumentStatus.Submitted, await stand.SheetStatusAsync());
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// fx-submitted-sheet-source-data (AC-U): the same rule on ANOTHER template, period and PI source, all created here -
    /// a "months in columns" table (October 2026) with month-column routing: the submitted October sheet receives the PI
    /// correction of its month column.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Submitted_month_column_sheet_of_another_template_receives_pi()
    {
        var october = new DateTime(2026, 10, 10, 0, 0, 0, DateTimeKind.Utc);
        var pi = new FakePi();
        pi.Set(Flow, october, 3m);

        var stand = await ArrangeAsync(pi, routing: true);
        using var app = stand.App;

        try
        {
            var from = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
            var to = new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc);

            await stand.CollectAsync(from, to);
            Assert.Equal([(202610, 3m)], await stand.StoredAsync(stand.MonthColumn!.Value));

            await stand.SubmitSheetAsync();
            pi.Set(Flow, october, 5m);
            await stand.CollectAsync(from, to);

            Assert.Equal([(202610, 5m)], await stand.StoredAsync(stand.MonthColumn!.Value));
            Assert.Equal(DocumentStatus.Submitted, await stand.SheetStatusAsync());
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// Q-17 разом зі збором: таблиця «місяці в колонках», прапор <c>Collection:MonthColumnRouting</c> увімкнено.
    /// Атрибут, змаплений на колонку жовтня, лягає в екземпляр жовтня; змаплений на не-місячну колонку — у якір
    /// року; повторне незмінне читання не пише й не ставить перерахунку; правка людини в колонці якоря не
    /// перезаписується.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-462")]
    [Trait("Decision", "Q-17")]
    public async Task Збір_із_маршрутизацією_місячних_колонок_пише_у_власника_без_повторних_записів()
    {
        var october = new DateTime(2026, 10, 10, 0, 0, 0, DateTimeKind.Utc);
        var pi = new FakePi();
        pi.Set(Flow, october, 3m);
        pi.Set(Flow, october.AddHours(1), 4m);
        pi.Set("E1|Plain", october, 9m);

        var stand = await ArrangeAsync(pi, routing: true);
        using var app = stand.App;

        try
        {
            var from = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
            var to = new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc);

            await stand.CollectAsync(from, to);

            Assert.Equal([(202610, 7m)], await stand.StoredAsync(stand.MonthColumn!.Value));
            Assert.Equal([(202601, 9m)], await stand.StoredAsync(stand.ColumnA));

            var recalculations = stand.Enqueued<IRecalculationJob>();
            var writes = await stand.CellWritesAsync();

            await stand.CollectAsync(from, to);

            // ⛔ МУТАЦІЯ: у IntegrationCellPatcher читати чинні значення фізично (без LogicalValuesAsync) — значення
            // якоря «змінюється» щопрогону: новий запис і новий перерахунок на кожен збір.
            Assert.Equal(recalculations, stand.Enqueued<IRecalculationJob>());
            Assert.Equal(writes, await stand.CellWritesAsync());

            // Правка людини колонки з чужим власником (лягає в якір) не перезаписується виправленням із PI.
            // ⛔ МУТАЦІЯ: шукати правки людини лише в екземплярі запиту (ManualCellsSql) — 12 замість 100.
            await stand.HumanEditAsync(stand.ColumnACode, 100m);
            Assert.Equal([(202601, 100m)], await stand.StoredAsync(stand.ColumnA));

            pi.Set("E1|Plain", october, 12m);
            await stand.CollectAsync(from, to);
            Assert.Equal([(202601, 100m)], await stand.StoredAsync(stand.ColumnA));
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// January of the year sheet is approved, October is open: the collection writes the October value, leaves the shared
    /// value (it belongs to January too) as it is, and says so in the coverage log. The job does not fail, now or on the
    /// next collection.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-integration-approved-month")]
    public async Task Approved_month_keeps_the_shared_value_and_the_open_month_is_still_collected()
    {
        var october = new DateTime(2026, 10, 10, 0, 0, 0, DateTimeKind.Utc);
        var from = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc);
        var pi = new FakePi();
        pi.Set(Flow, october, 3m);
        pi.Set("E1|Plain", october, 9m);

        var stand = await ArrangeAsync(pi, routing: true);
        using var app = stand.App;

        try
        {
            await stand.ReadColumnAByFormulaAsync();
            await stand.CollectAsync(from, to);
            Assert.Equal([(202601, 9m)], await stand.StoredAsync(stand.ColumnA));

            await stand.ApproveAsync(202601);
            pi.Set(Flow, october, 5m);
            pi.Set("E1|Plain", october, 12m);
            await stand.CollectAsync(from, to);

            Assert.Equal([(202610, 5m)], await stand.StoredAsync(stand.MonthColumn!.Value));
            Assert.Equal([(202601, 9m)], await stand.StoredAsync(stand.ColumnA));
            var events = await stand.CoverageEventsAsync(Ecr.Domain.Entities.Integration.CollectionCoverage.SkippedWriteConflict);
            var kept = Assert.Single(events, e => e.Contains(stand.ColumnACode, StringComparison.Ordinal));

            // The person who looks after the document reads which cell, which value is waiting and which month to return.
            Assert.True(Ecr.Application.Ports.JobProgressMessageCodec.TryDecode(kept, out var message));
            Assert.Equal("coverageEvents.approvedMonth", message.Key);
            Assert.EndsWith(":" + stand.ColumnACode, message.Params!["cell"], StringComparison.Ordinal);
            Assert.Equal("12", message.Params["value"]);
            Assert.Contains("202601", message.Params["months"], StringComparison.Ordinal);
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// ✎ D-462 (Q-17, варіант A рішення власника продукту): якір року ЗАКРИТИЙ — колонка відкритого жовтня
    /// записується, колонка якоря не чіпається, у журналі покриття подія з коміркою й періодом, прогін не падає.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЯ: прибрати <c>LockedOwnersAsync</c> у патчері — обробник відхиляє батч цілком (403 PeriodClosed),
    /// задача матеріалізації падає, і жовтень теж лишається порожнім.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-462")]
    [Trait("Decision", "Q-17")]
    public async Task Закритий_якір_року_колонка_місяця_пишеться_колонка_якоря_ні_і_є_подія()
    {
        var october = new DateTime(2026, 10, 10, 0, 0, 0, DateTimeKind.Utc);
        var pi = new FakePi();
        pi.Set(Flow, october, 3m);
        pi.Set("E1|Plain", october, 9m);

        var stand = await ArrangeAsync(pi, routing: true, closedAnchor: true);
        using var app = stand.App;

        try
        {
            await stand.CollectAsync(
                new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc));

            Assert.Equal([(202610, 3m)], await stand.StoredAsync(stand.MonthColumn!.Value));
            Assert.Empty(await stand.StoredAsync(stand.ColumnA));

            var events = await stand.CoverageEventsAsync(Ecr.Domain.Entities.Integration.CollectionCoverage.SkippedPeriodClosed);
            var skipped = Assert.Single(events);
            Assert.Contains("202601", skipped, StringComparison.Ordinal);
            Assert.Contains(stand.ColumnACode, skipped, StringComparison.Ordinal);
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// ✎ recalc-window (рішення 9-A, план «вікно проєкту» §6 п. 8): запис PI у чужий місяць-власник відсіюється за ЧИННИМ
    /// станом місяця для документа (правило шаблону, виняток «місяць відкрито для документа»), а не за збереженим станом
    /// періоду проєкту: якір року в проєкті ЗАКРИТИЙ, але для цього документа відкритий винятком — колонка якоря
    /// пишеться (обробник запису її приймає), події «пропущено: період закрито» немає.
    /// </summary>
    /// <remarks>
    /// ⛔ Червоне без зміни: <c>LockedOwnersAsync</c> читав <c>doc.Period.State = Closed</c> і знімав комірку з батча —
    /// колонка якоря лишалась порожньою, а в журналі покриття була подія. Парний тест
    /// <see cref="Закритий_якір_року_колонка_місяця_пишеться_колонка_якоря_ні_і_є_подія"/> (без винятку) лишається зеленим.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Якір_закритий_у_проєкті_але_відкритий_для_документа_колонка_якоря_пишеться_без_події()
    {
        var october = new DateTime(2026, 10, 10, 0, 0, 0, DateTimeKind.Utc);
        var pi = new FakePi();
        pi.Set(Flow, october, 3m);
        pi.Set("E1|Plain", october, 9m);

        var stand = await ArrangeAsync(pi, routing: true, closedAnchor: true);
        using var app = stand.App;

        try
        {
            await stand.ReopenForDocumentAsync(202601);
            await stand.CollectAsync(
                new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc));

            Assert.Equal([(202610, 3m)], await stand.StoredAsync(stand.MonthColumn!.Value));
            Assert.Equal([(202601, 9m)], await stand.StoredAsync(stand.ColumnA));
            Assert.Empty(await stand.CoverageEventsAsync(Ecr.Domain.Entities.Integration.CollectionCoverage.SkippedPeriodClosed));
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// ✎ recalc-window (рішення 9-A, план «вікно проєкту» §6 п. 8) зі СПРАВЖНІМ правилом шаблону: проєкт активний і у своєму
    /// вікні, збережений стан якоря (січень) у проєкті — ВІДКРИТИЙ. Два документи одного проєкту й місяця: шаблон із
    /// помісячним правилом (<c>RuleKind = Monthly</c>, набір зсувів уже закрив січень, жовтень ще відкритий) і шаблон
    /// «усе вікно» (<c>WholeWindowAll</c>). Запис PI у місяць-власник (січень) першому документу відмовлено — колонка якоря
    /// порожня, подія «пропущено: період закрито», колонка жовтня записана; другому документу записано обидві колонки.
    /// </summary>
    /// <remarks>
    /// ⛔ Червоне без зміни: <c>LockedOwnersAsync</c> читав збережений стан періоду ПРОЄКТУ (відкритий) і лишав комірку якоря
    /// в батчі першого документа — обробник запису (правило шаблону) відхиляв батч цілком, матеріалізація падала, і жовтень
    /// теж лишався порожнім. Годинник хоста зафіксовано (<see cref="RuleNow"/>): стан за правилом шаблону рахується від
    /// дат, і тест не має залежати від дня запуску.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Правило_шаблону_помісячне_закрило_якір_запис_PI_відмовлено_а_шаблон_на_все_вікно_пишеться()
    {
        var october = new DateTime(2026, 10, 10, 0, 0, 0, DateTimeKind.Utc);
        var pi = new FakePi();
        pi.Set(Flow, october, 3m);
        pi.Set("E1|Plain", october, 9m);
        pi.Set("E1|Flow2", october, 4m);
        pi.Set("E1|Plain2", october, 7m);

        var stand = await ArrangeAsync(pi, routing: true, clockNow: RuleNow);
        using var app = stand.App;
        TemplateRuleSeed? seed = null;

        try
        {
            seed = await stand.ArrangeTemplateRulesAsync(RuleNow);
            await stand.CollectAsync(
                new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc));

            // Шаблон із помісячним правилом: жовтень записано, якір (закритий правилом) — ні, подія є.
            Assert.Equal([(202610, 3m)], await stand.StoredAsync(stand.MonthColumn!.Value));
            Assert.Empty(await stand.StoredAsync(stand.ColumnA));
            var skipped = Assert.Single(
                await stand.CoverageEventsAsync(Ecr.Domain.Entities.Integration.CollectionCoverage.SkippedPeriodClosed));
            Assert.Contains("202601", skipped, StringComparison.Ordinal);
            Assert.Contains(stand.ColumnACode, skipped, StringComparison.Ordinal);

            // Шаблон «усе вікно» в тому самому проєкті й місяці: записано обидві колонки.
            Assert.Equal([(202610, 4m)], await stand.StoredAsync(seed.MonthColumn, seed.DocumentId));
            Assert.Equal([(202601, 7m)], await stand.StoredAsync(seed.ColumnA, seed.DocumentId));
        }
        finally
        {
            if (seed is not null)
            {
                await stand.CleanupTemplateRulesAsync(seed);
            }

            await stand.DeactivateAsync();
        }
    }

    /// <summary>
    /// D-462 (a period of a year) and fx-submitted-sheet-source-data: a collection by hand for the YEAR fills the cell with the sum
    /// of the year and the result follows; the sheet is submitted, and corrections and removals in PI still reach the cell at once,
    /// without a recall.
    /// </summary>
    /// <remarks>
    /// Mutation: add <c>Submitted</c> to the states <c>SourceMonthRule</c> keeps from a source — the cell stays as submitted, red.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-462")]
    public async Task Submitted_sheet_of_a_year_receives_corrections_and_removals_at_once()
    {
        var january = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        var june = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        var pi = new FakePi();
        pi.Set(Flow, january, 1.5m);
        pi.Set(Flow, june, 2.5m);

        var stand = await ArrangeAsync(pi, routing: false, annual: true);
        using var app = stand.App;
        var yearFrom = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var yearTo = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        try
        {
            // 1. Збір за рік (53 шматки по 7 діб): сума року 4 → EMISSION 10.
            await stand.CollectAsync(yearFrom, yearTo);
            Assert.Equal(4m, await stand.CellAsync(stand.ColumnA));
            var first = await stand.EmissionAsync();
            Assert.Equal(10m, first.Value);

            // 2. The submitted sheet of the year receives the correction (June) and the removal (January) at once.
            await stand.SubmitSheetAsync();
            pi.Set(Flow, june, 6.5m);
            pi.Remove(Flow, january);
            await stand.CollectAsync(yearFrom, yearTo);
            Assert.Equal([june], await stand.RawTimestampsAsync());
            Assert.Equal(6.5m, await stand.CellAsync(stand.ColumnA));
            var caughtUp = await stand.EmissionAsync();
            Assert.Equal(16.25m, caughtUp.Value);
            Assert.NotEqual(first.RunId, caughtUp.RunId);
            Assert.Equal(DocumentStatus.Submitted, await stand.SheetStatusAsync());

            // 3. The recall returns the sheet to work with the same number.
            await stand.RecallSheetAsync();
            Assert.Equal(6.5m, await stand.CellAsync(stand.ColumnA));
            Assert.Equal(16.25m, (await stand.EmissionAsync()).Value);
        }
        finally
        {
            await stand.DeactivateAsync();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Стенд
    // ─────────────────────────────────────────────────────────────────────────

    private async Task<Stand> ArrangeAsync(
        FakePi pi, bool routing, bool closedAnchor = false, bool annual = false, DateTime? clockNow = null)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = routing
            ? await builder.BuildAsync(202610, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12)
            : await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);

        var now = DateTime.UtcNow;
        string rowKey;
        int columnA;
        string columnACode;
        var emissionColumn = 0;
        int? monthColumn = routing ? doc.MonthColumnDefIds[9] : null;

        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));

            if (routing)
            {
                // Календар року: усі місяці відкриті (як MonthColumnRoutedWriteApiTests).
                for (var m = 1; m <= 12; m++)
                {
                    var key = 202600 + m;
                    var period = key == 202610
                        ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == key)
                        : db.Periods.Add(new Period(
                            doc.ProjectId, new PeriodKey(key), (byte)m,
                            new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)))).Entity;
                    period.AdvanceTo(closedAnchor && m == 1 ? PeriodState.Closed : PeriodState.Open, now);
                }
            }
            else
            {
                if (annual)
                {
                    // Річний період: 2026-01-01 … 2026-12-31, проєкт `Yearly` (PI-збір — річна звітність).
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE doc.Period SET PeriodEnd = {new DateOnly(2026, 12, 31)} WHERE ProjectId = {doc.ProjectId} AND PeriodKey = {doc.PeriodKey.Value}");
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE doc.Project SET PeriodKind = {(byte)PeriodKind.Yearly} WHERE Id = {doc.ProjectId}");
                }

                var period = await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == doc.PeriodKey.Value);
                period.TransitionTo(PeriodState.Open, now);
            }

            await db.SaveChangesAsync();

            rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
            columnA = doc.ColumnDefIds[1];
            columnACode = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == columnA).Select(c => c.Code).SingleAsync();

            if (!routing)
            {
                // Колонка-приймач виходу методології (тип Calculated, ECR-TMPL-4227).
                var emission = new ColumnDef(
                    doc.TableDefId, EcrCode.Create("EMISSION"), Name("Emission"), 10, CellDataType.Calculated);
                db.ColumnDefs.Add(emission);
                await db.SaveChangesAsync();
                emissionColumn = emission.Id;

                // ✎ 17.12: методологія — скрипт, а `rows from` бачить лише опубліковані версії шаблонів.
                var templateVersion = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
                if (templateVersion.Status != TemplateVersionStatus.Published)
                {
                    templateVersion.Publish(1, now);
                    await db.SaveChangesAsync();
                }
            }
        }

        var tag = Guid.NewGuid().ToString("N")[..8];
        int entityId;
        int userId;
        var userName = $"pie2e_{tag}";

        await using (var db = builder.CreateContext())
        {
            var dataSource = new DataSource(
                EcrCode.Create($"PI{tag}"), Name("D-462 PI"), ExternalTransport.PiSqlClient, "pi-sql.example", $"PiAf.{tag}");
            db.DataSources.Add(dataSource);
            await db.SaveChangesAsync();

            var entity = new SourceEntity(dataSource.Id, $"E1{tag}", RegistrySourceKind.External);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            entityId = entity.Id;

            var flowTarget = routing ? monthColumn!.Value : columnA;
            var flow = EntityFieldMap.ToColumn(entity.Id, Flow, flowTarget);
            flow.SetMaterialization(rowKey, AggregationKind.Sum);
            db.EntityFieldMaps.Add(flow);

            if (routing)
            {
                var plain = EntityFieldMap.ToColumn(entity.Id, "E1|Plain", columnA);
                plain.SetMaterialization(rowKey, AggregationKind.Sum);
                db.EntityFieldMaps.Add(plain);
            }

            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);

            var role = new Role(EcrCode.Create($"PIE{tag}"), Name("D-462 e2e"));
            db.Roles.Add(role);
            await db.SaveChangesAsync();

            foreach (var permission in new[]
                     {
                         "Document.View", "Calculation.View", "Calculation.EditFormula",
                         "Calculation.EditRule", "Calculation.Publish", "Calculation.Recalculate",
                     })
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            userId = user.Id;
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Approve));
            await db.SaveChangesAsync();
        }

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var factory = new EcrApiFactory(sql);
        var app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IBackgroundJobScheduler>();
            services.AddSingleton(jobs);
            services.RemoveAll<IExternalDataSource>();
            services.AddScoped<IExternalDataSource>(_ => pi);

            // ✎ recalc-window: стан місяця за правилом шаблону рахується від годинника — тест правила його фіксує.
            if (clockNow is { } fixedNow)
            {
                services.RemoveAll<Ecr.Domain.Abstractions.IClock>();
                services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(fixedNow));
            }
        }));

        // ⚠ Прапор Q-17 — змінною оточення на час СТАРТУ хоста (як MonthColumnRoutedWriteApiTests): хост
        // будується першим `CreateClient`, і саме тоді конфігурація читає змінну.
        HttpClient client;
        Environment.SetEnvironmentVariable(RoutingVariable, routing ? "true" : "false");
        try
        {
            client = app.CreateClient();
        }
        finally
        {
            Environment.SetEnvironmentVariable(RoutingVariable, null);
        }

        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"вхід: {login.StatusCode}: {factory.ErrorsText}");

        var stand = new Stand(
            factory, app, client, jobs, builder, doc, entityId, rowKey, columnA, columnACode, emissionColumn, monthColumn, userId);

        if (!routing)
        {
            await stand.ArrangeMethodologyAsync();
        }

        return stand;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>✎ recalc-window: другий документ проєкту (шаблон «усе вікно») і те, що тест правила має прибрати.</summary>
    private sealed record TemplateRuleSeed(
        long DocumentId, int TemplateId, int MonthColumn, int ColumnA, int SpareProjectId, int PolicyId);

    /// <summary>Результат методології: число і прогін, що його дав.</summary>
    private sealed record Emission(decimal Value, long RunId);

    private sealed class Stand(
        EcrApiFactory factory,
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app,
        HttpClient client,
        IBackgroundJobScheduler jobs,
        TestDocumentBuilder builder,
        TestDocument doc,
        int entityId,
        string rowKey,
        int columnA,
        string columnACode,
        int emissionColumn,
        int? monthColumn,
        int userId) : IDisposable
    {
        private int pumped;

        public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> App { get; } = app;

        public int ColumnA { get; } = columnA;

        public string ColumnACode { get; } = columnACode;

        public int? MonthColumn { get; } = monthColumn;

        /// <summary>Скільки разів ставили задачу цього типу.</summary>
        public int Enqueued<TJob>() => EnqueueCalls().Count(c => c.Type == typeof(TJob));

        /// <summary>Ручний збір діапазону: задача збору і все, що вона поставила, — до порожньої черги.</summary>
        public async Task CollectAsync(DateTime from, DateTime to)
        {
            await RunJobAsync(typeof(ICollectionJob), new CollectionJobRequest(entityId, from, to, Manual: true));
            await PumpAsync();
        }

        /// <summary>Виняток «місяць відкрито для документа» (B69) — на добу від зараз.</summary>
        public async Task ReopenForDocumentAsync(int periodKey)
        {
            await using var db = builder.CreateContext();
            var userId = await db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            db.DocumentPeriodReopens.Add(Ecr.Domain.Entities.Documents.DocumentPeriodReopen.Open(
                doc.DocumentId, periodKey, DateTime.UtcNow.AddDays(1), "recalc-window test", userId, DateTime.UtcNow));
            await db.SaveChangesAsync();
        }

        public async Task<decimal?> CellAsync(int columnDefId)
        {
            await using var db = builder.CreateContext();

            return await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == doc.PeriodKey.Value && c.TableRowId == doc.RowIds[0] && c.ColumnDefId == columnDefId)
                .Select(c => c.ValueNumeric)
                .SingleOrDefaultAsync();
        }

        /// <summary>Збережені значення колонки за періодами (усі екземпляри документа).</summary>
        /// <summary>
        /// ✎ recalc-window: проєкт стенда стає активним (у своєму вікні), шаблон стенда отримує помісячне правило з набором
        /// зсувів (0, 190, 200), а другий документ (власний шаблон, правило «усе вікно») переходить у той самий проєкт
        /// з двома мапінгами тієї самої сутності PI: потік → жовтень, звичайна колонка → якір.
        /// </summary>
        public async Task<TemplateRuleSeed> ArrangeTemplateRulesAsync(DateTime now)
        {
            var other = await builder.BuildAsync(
                202610, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);

            await using var db = builder.CreateContext();
            var policy = new PeriodPolicy(EcrCode.Create($"PIW{other.TemplateId}"), 0, 190, 200, 45);
            db.PeriodPolicies.Add(policy);
            db.DocumentSheets.Add(new DocumentSheet(other.DocumentId, other.SheetDefId));
            var project = await db.Projects.SingleAsync(p => p.Id == doc.ProjectId);
            project.Activate(now.AddDays(-1));
            await db.SaveChangesAsync();

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Document SET ProjectId = {doc.ProjectId}, TemplateId = {other.TemplateId} WHERE Id = {other.DocumentId}");

            var own = await db.ProjectTemplates.SingleOrDefaultAsync(t => t.ProjectId == doc.ProjectId && t.TemplateId == doc.TemplateId)
                      ?? db.ProjectTemplates.Add(new ProjectTemplate(doc.ProjectId, doc.TemplateId, doc.TemplateVersionId)).Entity;
            own.SetRule(ProjectTemplateRuleKind.Monthly, policy.Id, null, null, Project.MaxWindowOffsetDays);
            db.ProjectTemplates.Add(new ProjectTemplate(
                doc.ProjectId, other.TemplateId, other.TemplateVersionId, ProjectTemplateRuleKind.WholeWindowAll));

            var otherRowKey = await db.TableRows.AsNoTracking()
                .Where(r => r.Id == other.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
            var flow = EntityFieldMap.ToColumn(entityId, "E1|Flow2", other.MonthColumnDefIds[9]);
            flow.SetMaterialization(otherRowKey, AggregationKind.Sum);
            var plain = EntityFieldMap.ToColumn(entityId, "E1|Plain2", other.ColumnDefIds[1]);
            plain.SetMaterialization(otherRowKey, AggregationKind.Sum);
            db.EntityFieldMaps.AddRange(flow, plain);
            await db.SaveChangesAsync();

            return new TemplateRuleSeed(
                other.DocumentId, other.TemplateId, other.MonthColumnDefIds[9], other.ColumnDefIds[1], other.ProjectId, policy.Id);
        }

        /// <summary>Прибирає те, що <see cref="ArrangeTemplateRulesAsync"/> додав поза будівником (спільна база колекції).</summary>
        public async Task CleanupTemplateRulesAsync(TemplateRuleSeed seed)
        {
            await using var db = builder.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Document SET ProjectId = {seed.SpareProjectId}, TemplateId = NULL WHERE Id = {seed.DocumentId}");
            await db.ProjectTemplates.Where(t => t.ProjectId == doc.ProjectId).ExecuteDeleteAsync();
            await db.PeriodPolicies.Where(p => p.Id == seed.PolicyId).ExecuteDeleteAsync();
            await db.Projects.Where(p => p.Id == doc.ProjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProjectStatus.Draft));
        }

        public Task<List<(int Period, decimal Value)>> StoredAsync(int columnDefId) => StoredAsync(columnDefId, doc.DocumentId);

        public async Task<List<(int Period, decimal Value)>> StoredAsync(int columnDefId, long documentId)
        {
            await using var db = builder.CreateContext();

            var rows = await (
                    from c in db.CellValues.AsNoTracking()
                    join r in db.TableRows.AsNoTracking() on new { c.PeriodKeyValue, Id = c.TableRowId } equals new { r.PeriodKeyValue, r.Id }
                    join i in db.TableInstances.AsNoTracking() on new { r.PeriodKeyValue, Id = r.TableInstanceId } equals new { i.PeriodKeyValue, i.Id }
                    where i.DocumentId == documentId && c.ColumnDefId == columnDefId && c.ValueNumeric != null
                    select new { c.PeriodKeyValue, c.ValueNumeric })
                .ToListAsync();

            return [.. rows.Select(r => (r.PeriodKeyValue, r.ValueNumeric!.Value)).OrderBy(r => r.PeriodKeyValue)];
        }

        /// <summary>
        /// Відбиток запису в документ: версії всіх рядків документа (будь-який запис комірки «торкає» рядок) і
        /// кількість рядків журналу комірок.
        /// </summary>
        public async Task<string> CellWritesAsync()
        {
            await using var db = builder.CreateContext();

            var versions = await (
                    from r in db.TableRows.AsNoTracking()
                    join i in db.TableInstances.AsNoTracking() on new { r.PeriodKeyValue, Id = r.TableInstanceId } equals new { i.PeriodKeyValue, i.Id }
                    where i.DocumentId == doc.DocumentId
                    orderby r.PeriodKeyValue, r.Id
                    select r.RowVersion)
                .ToListAsync();

            var audit = await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM aud.CellChange WHERE DocumentId = {doc.DocumentId}")
                .SingleAsync();

            return string.Join(",", versions.Select(Convert.ToBase64String)) + "|" + audit.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Подає аркуш (стан у базі; автор — користувач стенда, маршруту немає).</summary>
        public async Task SubmitSheetAsync()
        {
            await using var db = builder.CreateContext();
            var state = new Ecr.Domain.Entities.Workflow.ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
            state.Submit(userId, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        /// <summary>A formula of December reads column A: an approved month then refuses its edit (B79).</summary>
        public async Task ReadColumnAByFormulaAsync()
        {
            await using var db = builder.CreateContext();
            var formula = new Ecr.Domain.Entities.Configuration.FormulaDef(
                doc.TableDefId, FormulaScope.Column, $"[{ColumnACode}] * 2", ExpressionDialect.Template);
            formula.AssignColumn(doc.MonthColumnDefIds[11]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.FormulaDependencies.Add(Ecr.Domain.Entities.Configuration.FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, doc.TableDefId, rowKey: null, ColumnA, filterJson: null, periodOffset: null, sortOrder: 0));
            await db.SaveChangesAsync();
        }

        /// <summary>The sheet of the document is approved for the month <paramref name="periodKey"/>.</summary>
        public async Task ApproveAsync(int periodKey)
        {
            await using var db = builder.CreateContext();
            var state = new Ecr.Domain.Entities.Workflow.ApprovalState(doc.DocumentId, doc.SheetDefId, periodKey);
            state.Submit(userId, DateTime.UtcNow);
            state.Approve(userId, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        /// <summary>Відкликає подання маршрутом API і виконує все, що воно поставило в чергу.</summary>
        public async Task RecallSheetAsync()
        {
            var response = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{doc.DocumentId}/recall", UriKind.Relative),
                new { sheetDefId = doc.SheetDefId, periodKey = doc.PeriodKey.Value, reason = "D-462 e2e: повернення в роботу" });
            Assert.True(response.IsSuccessStatusCode, $"відкликання: {response.StatusCode}: {await response.Content.ReadAsStringAsync()}: {factory.ErrorsText}");
            await PumpAsync();
        }

        /// <summary>Тіла подій журналу покриття сутності з цим статусом.</summary>
        public async Task<List<string>> CoverageEventsAsync(string status)
        {
            await using var db = builder.CreateContext();

            return await db.CollectionCoverages.AsNoTracking()
                .Where(c => c.SourceEntityId == entityId && c.Status == status)
                .Select(c => c.Details ?? string.Empty)
                .ToListAsync();
        }

        /// <summary>Сира відповідь <c>calculation-results</c> актуального прогону.</summary>
        public async Task<string> ResultsBodyAsync()
        {
            var response = await client.GetAsync(new Uri(
                $"/api/v1/documents/{doc.DocumentId}/calculation-results?periodKey={doc.PeriodKey.Value}", UriKind.Relative));
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"результати: {response.StatusCode}: {body}: {factory.ErrorsText}");
            return body;
        }

        public async Task<List<DateTime>> RawTimestampsAsync()
        {
            await using var db = builder.CreateContext();

            return await db.RawDataPoints.AsNoTracking()
                .Where(p => p.SourceEntityId == entityId && p.SourcePath == Flow)
                .OrderBy(p => p.Timestamp)
                .Select(p => p.Timestamp)
                .ToListAsync();
        }

        public async Task<long> RawRunIdAsync(DateTime timestamp)
        {
            await using var db = builder.CreateContext();

            return await db.RawDataPoints.AsNoTracking()
                .Where(p => p.SourceEntityId == entityId && p.SourcePath == Flow && p.Timestamp == timestamp)
                .Select(p => p.CollectionRunId)
                .SingleAsync();
        }

        /// <summary>EMISSION актуального прогону — так, як його бачить користувач (<c>calculation-results</c>).</summary>
        public async Task<Emission> EmissionAsync()
        {
            var response = await client.GetAsync(new Uri(
                $"/api/v1/documents/{doc.DocumentId}/calculation-results?periodKey={doc.PeriodKey.Value}", UriKind.Relative));
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"результати: {response.StatusCode}: {body}: {factory.ErrorsText}");

            var emission = JsonDocument.Parse(body).RootElement.EnumerateArray().FirstOrDefault(
                r => string.Equals(r.GetProperty("outputCode").GetString(), "EMISSION", StringComparison.Ordinal));
            Assert.True(emission.ValueKind == JsonValueKind.Object, $"немає EMISSION: {body}; {factory.ErrorsText}");

            await using var db = builder.CreateContext();
            var runId = await db.CalculationResults.AsNoTracking()
                .Where(r => r.DocumentId == doc.DocumentId && r.PeriodKey == doc.PeriodKey.Value && r.OutputCode == "EMISSION")
                .OrderByDescending(r => r.CalculationRunId)
                .Select(r => r.CalculationRunId)
                .FirstAsync();

            return new Emission(JsonNumber.AsDecimal(emission.GetProperty("value")), runId);
        }

        public async Task HumanEditAsync(string columnCode, decimal value)
        {
            var response = await HumanPatchAsync(columnCode, value);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"правка людини: {response.StatusCode}: {await response.Content.ReadAsStringAsync()}: {factory.ErrorsText}");
            await PumpAsync();
        }

        /// <summary>fx-submitted-sheet-source-data: approves the submitted sheet (state in the database, no route).</summary>
        public async Task ApproveSheetAsync()
        {
            await using var db = builder.CreateContext();
            var state = await db.ApprovalStates.SingleAsync(
                s => s.DocumentId == doc.DocumentId && s.SheetDefId == doc.SheetDefId && s.PeriodKey == doc.PeriodKey.Value);
            state.Approve(userId, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        /// <summary>fx-submitted-sheet-source-data: state of the stand sheet.</summary>
        public async Task<DocumentStatus> SheetStatusAsync()
        {
            await using var db = builder.CreateContext();
            return await db.ApprovalStates.AsNoTracking()
                .Where(s => s.DocumentId == doc.DocumentId && s.SheetDefId == doc.SheetDefId && s.PeriodKey == doc.PeriodKey.Value)
                .Select(s => s.Status)
                .SingleAsync();
        }

        /// <summary>The history row a recalculation writes when it switches to other results.</summary>
        public async Task NoteChangedResultsAsync(int numbers)
        {
            await using var db = builder.CreateContext();
            var reason = $"{Ecr.Domain.Entities.Workflow.SourceRefreshWords.Results}={numbers}";
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, [At], Reason)
                SELECT DocumentId, SheetDefId, PeriodKey, Status, Status, 7, DATEADD(SECOND, 1, SubmittedAt), {reason}
                  FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId} AND SheetDefId = {doc.SheetDefId}
                """);
        }

        /// <summary>A record of the journal in the same month, of a column that isn't of the sheet.</summary>
        public async Task NoteChangeOfAnotherSheetAsync()
        {
            await using var db = builder.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                SELECT TOP (1) c.ChangedAt, c.PeriodKey, c.DocumentId, c.TableRowId, c.RowKey, 2147483000, N'1', N'2', c.ChangedByUserId, c.Origin
                  FROM aud.CellChange AS c
                 WHERE c.DocumentId = {doc.DocumentId} AND c.PeriodKey = {doc.PeriodKey.Value} ORDER BY c.ChangedAt DESC, c.Id DESC
                """);
        }

        /// <summary>Whether somebody holds the exclusive lock of the sheet right now.</summary>
        public bool SheetIsLocked()
        {
            using var db = builder.CreateContext();
            var resource = SheetEditGate.ResourceOf(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
            return db.Database.SqlQuery<int>($"SELECT APPLOCK_TEST('public', {resource}, 'Shared', 'Session') AS Value").AsEnumerable().Single() == 0;
        }

        /// <summary>The list the person who approves reads.</summary>
        public async Task<Ecr.Application.Audit.ChangesSinceSubmissionPage> ChangesSinceSubmissionAsync()
            => (await client.GetFromJsonAsync<Ecr.Application.Audit.ChangesSinceSubmissionPage>(
                new Uri(
                    $"/api/v1/documents/{doc.DocumentId}/sheets/{doc.SheetDefId}/changes-since-submission?periodKey={doc.PeriodKey.Value}",
                    UriKind.Relative)))!;

        /// <summary>The approval of a person who read the list with this token.</summary>
        public Task<HttpResponseMessage> ApproveAsync(string? seenChanges)
            => client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{doc.DocumentId}/approve", UriKind.Relative),
                new { doc.SheetDefId, PeriodKey = doc.PeriodKey.Value, Approved = true, SeenChanges = seenChanges });

        /// <summary>Code of the source of the stand.</summary>
        public string SourceCode { get; private set; } = string.Empty;

        /// <summary>History rows about values of a source, and the sources named for the changes after the submission.</summary>
        public async Task<(List<string?> Reasons, List<int?> By, List<string?> Sources)> SourceTraceAsync()
        {
            await using var db = builder.CreateContext();
            SourceCode = await db.SourceEntities.AsNoTracking().Where(e => e.Id == entityId).Select(e => e.Code).SingleAsync();
            var submittedAt = await db.ApprovalStates.AsNoTracking()
                .Where(s => s.DocumentId == doc.DocumentId && s.SheetDefId == doc.SheetDefId).Select(s => s.SubmittedAt).SingleAsync();
            var events = await db.ApprovalEvents.AsNoTracking()
                .Where(e => e.DocumentId == doc.DocumentId && e.Action == Ecr.Domain.Entities.Workflow.ApprovalAction.SourceRefreshed)
                .Select(e => new { e.Reason, e.ByUserId }).ToListAsync();
            var sources = await db.Database
                .SqlQuery<string?>(
                    $"SELECT Reason AS Value FROM aud.CellChange WHERE DocumentId = {doc.DocumentId} AND Origin = N'Integration' AND ChangedAt > {submittedAt}")
                .ToListAsync();
            return ([.. events.Select(e => e.Reason)], [.. events.Select(e => e.ByUserId)], sources);
        }

        /// <summary>A person's PATCH of one cell of the stand row; the response as is.</summary>
        public async Task<HttpResponseMessage> HumanPatchAsync(string columnCode, decimal value)
        {
            var slice = await client.GetStringAsync(
                new Uri($"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}", UriKind.Relative));
            return await client.PatchAsJsonAsync(
                new Uri($"/api/v1/documents/{doc.DocumentId}/cells", UriKind.Relative),
                new
                {
                    tableInstanceId = doc.TableInstanceId,
                    periodKey = doc.PeriodKey.Value,
                    origin = "UserEdit",
                    rows = new[]
                    {
                        new
                        {
                            rowKey,
                            baseVersion = await RowVersionAsync(),
                            cells = new object[] { new { columnCode, value, expected = SeenCell.Of(slice, rowKey, columnCode) } },
                        },
                    },
                });
        }

        /// <summary>Методологія-скрипт через API: EF = 2.5, EMISSION = row.A × EF (прив'язку до EMISSION дає публікація), публікація.</summary>
        public async Task ArrangeMethodologyAsync()
        {
            var methodology = await SendAsync(HttpMethod.Post, "/api/v1/methodologies", new
            {
                code = $"PIE_{Guid.NewGuid():N}"[..20],
                nameL10n = new Dictionary<string, string> { ["en"] = "D-462 e2e" },
                kind = "DataDriven",
                group = (string?)null,
            });
            var methodologyId = methodology.GetProperty("id").GetInt32();
            var root = $"/api/v1/methodologies/{methodologyId}";

            var versionId = (await SendAsync(HttpMethod.Post, $"{root}/versions", new
            {
                versionNumber = "1.0.0",
                copyFromVersionId = (int?)null,
                level = "Configuration",
                engine = "Script",
            })).GetProperty("id").GetInt32();
            var version = $"{root}/versions/{versionId}";

            // ✎ 17.12 (integ-ms-formulas-api-retire): методологія — скриптом (формульного авторингу немає); числа ті самі.
            string tableCode;
            await using (var db = builder.CreateContext())
            {
                // `Шаблон.Таблиця`: код таблиці фікстури спільний для багатьох шаблонів спільної тестової бази.
                var templateCode = await db.TemplateVersions.AsNoTracking()
                    .Where(v => v.Id == doc.TemplateVersionId)
                    .Join(db.Templates.AsNoTracking(), v => v.TemplateId, t => t.Id, (_, t) => t.Code)
                    .SingleAsync();
                var table = await db.TableDefs.AsNoTracking().Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
                tableCode = $"{templateCode}.{table}";
            }

            var text = $"rows from {tableCode};\nconst EF = 2.5;\noutput EMISSION : t = row.{ColumnACode} * EF;";
            var saved = await SendAsync(HttpMethod.Put, $"{version}/script", new { text });
            Assert.True(saved.GetProperty("diagnostics").GetArrayLength() == 0, $"діагностики скрипта: {saved}");

            var input = string.Create(
                CultureInfo.InvariantCulture,
                $$"""
                  {"documentId":{{doc.DocumentId}},"tableInstanceId":{{doc.TableInstanceId}},
                   "periodKey":{"value":{{doc.PeriodKey.Value}}},"sourceRowKey":"{{rowKey}}",
                   "arguments":[{"argumentCode":"{{ColumnACode}}","value":4,"valueString":null,"unitId":null}]}
                  """);
            await SendAsync(HttpMethod.Put, $"{version}/tests/GOLDEN", new
            {
                inputJson = input,
                expectedJson = """{"EMISSION":10}""",
                tolerance = 0.0001m,
            });
            await SendAsync(HttpMethod.Post, $"{version}/publish", new
            {
                changeReason = "D-462 e2e",
                effectiveFrom = "2025-01-01",
            });

            // Прив'язку виходу EMISSION до однойменної Calculated-колонки дає публікація скрипта.
            await using (var db = builder.CreateContext())
            {
                Assert.True(
                    await db.CalculationBindings.AsNoTracking().AnyAsync(
                        x => x.MethodologyId == methodologyId && x.ColumnDefId == emissionColumn && x.OutputCode == "EMISSION"),
                    "публікація скрипта не прив'язала EMISSION");
            }
        }

        /// <summary>Знімає сутність з активних: стенд не має фарбувати здоров'я джерел для сусідніх тестів.</summary>
        public async Task DeactivateAsync()
        {
            await using var db = builder.CreateContext();
            await db.SourceEntities.Where(e => e.Id == entityId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));
        }

        public void Dispose()
        {
            client.Dispose();
            App.Dispose();
            factory.Dispose();
        }

        private async Task<string?> RowVersionAsync()
        {
            await using var db = builder.CreateContext();
            var version = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.Id == doc.RowIds[0])
                .Select(r => r.RowVersion)
                .SingleAsync();
            return Convert.ToBase64String(version);
        }

        /// <summary>Виконує постановки, що з'явилися після попереднього прогону, доки нові не скінчаться.</summary>
        private async Task PumpAsync()
        {
            for (var guard = 0; guard < 50; guard++)
            {
                var calls = EnqueueCalls();
                if (pumped >= calls.Count)
                {
                    return;
                }

                var (type, payload) = calls[pumped++];
                if (type == typeof(ICollectionJob) || type == typeof(IMaterializeCollectedDataJob)
                    || type == typeof(IRecalculationJob) || type == typeof(IFormulaRecalculationJob))
                {
                    await RunJobAsync(type, payload);
                }
            }

            Assert.Fail("черга задач не вичерпалася за 50 кроків");
        }

        private async Task RunJobAsync(Type type, object? payload)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var job = (IBackgroundJob)scope.ServiceProvider.GetRequiredService(type);
            await job.ExecuteAsync(payload, NoProgress.Instance, CancellationToken.None);
        }

        /// <summary>Усі постановки в чергу в порядку викликів: тип задачі і payload.</summary>
        private List<(Type Type, object? Payload)> EnqueueCalls()
            => [.. jobs.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name is "EnqueueAsync" or "EnqueueExclusiveAsync" or "EnqueueCoalescedAsync")
                .Select(c => (
                    c.GetMethodInfo().GetGenericArguments()[0],
                    c.GetMethodInfo().Name == "EnqueueAsync" ? c.GetArguments()[0] : c.GetArguments()[1]))];

        private async Task<JsonElement> SendAsync(HttpMethod method, string url, object body)
        {
            using var request = new HttpRequestMessage(method, new Uri(url, UriKind.Relative)) { Content = JsonContent.Create(body) };
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{method} {url}: {response.StatusCode}: {text}: {factory.ErrorsText}");
            return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    /// <summary>Прогрес без запису.</summary>
    private sealed class NoProgress : IJobProgress
    {
        public static readonly NoProgress Instance = new();

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// PI в пам'яті: атрибут → точки за міткою. Поводиться як адаптери PI: <c>[From, To)</c>, не більше
    /// <c>MaxPoints</c>, повний батч — хвіст від мітки останньої точки.
    /// </summary>
    private sealed class FakePi : IExternalDataSource
    {
        private readonly Dictionary<string, SortedDictionary<DateTime, decimal>> points = new(StringComparer.Ordinal);

        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public void Set(string path, DateTime at, decimal value)
        {
            lock (points)
            {
                if (!points.TryGetValue(path, out var series))
                {
                    points[path] = series = [];
                }

                series[at] = value;
            }
        }

        public void Remove(string path, DateTime at)
        {
            lock (points)
            {
                points[path].Remove(at);
            }
        }

        public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SourceEntityDescriptor>>([]);

        public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
        {
            List<SourceDataPoint> page;

            lock (points)
            {
                page = points.TryGetValue(request.SourcePath, out var series)
                    ? [.. series
                        .Where(p => p.Key >= request.FromUtc && p.Key < request.ToUtc)
                        .Take(request.MaxPoints)
                        .Select(p => new SourceDataPoint(request.SourcePath, p.Key, p.Value, null, null, "Good"))]
                    : [];
            }

            var truncated = page.Count > 0 && page.Count >= request.MaxPoints;

            return Task.FromResult(new CollectionResult(
                page, truncated ? [new TimeInterval(page[^1].Timestamp, request.ToUtc)] : [], null));
        }
    }
}
