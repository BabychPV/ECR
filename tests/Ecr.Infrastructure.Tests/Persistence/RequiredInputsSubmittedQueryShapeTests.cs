// tests/Ecr.Infrastructure.Tests/Persistence/RequiredInputsSubmittedQueryShapeTests.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ b29 required-inputs-server (P-1202-REQUIRED-SUBMITTED-NO-MARKS): форма й значення читань, що мають мовчати про «бракує
/// входів» поданого місяця. Читання проблем — один запит із перевіркою стану цього ж аркуша й періоду (ключ партиції в
/// предикаті); лічильники переліку документів (<see cref="DocumentListSummaryStore"/>) читають лише підсумок перевірки
/// (<c>wf.ValidationResult.ErrorCount</c>) і <c>MissingInputs</c> (Warn) у себе не рахують.
/// </summary>
/// <remarks>
/// Мутації: прибрати умову стану з <c>CalculationIssueStore.ListAsync</c> — перший тест червоний (форма) і
/// <c>CalculationIssueStoreTests</c> (значення); додати у зведення рахунок <c>calc.CalculationIssue</c> чи
/// <c>WarningCount</c> у «З зауваженнями» — другий тест червоний.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class RequiredInputsSubmittedQueryShapeTests(SqlServerFixture sql)
{
    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Читання_проблем_одним_запитом_зі_станом_аркуша_за_цей_період()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202707);
        await SeedMissingInputsAsync(f, submitted: true);
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);

        var rows = await new CalculationIssueStore(db, new TestClock(T0))
            .ListAsync(f.Document.DocumentId, f.Period, null, CancellationToken.None);

        Assert.Empty(rows);
        var text = Assert.Single(recorder.Texts);
        Assert.Contains("ApprovalState", text, StringComparison.Ordinal);
        Assert.Contains("PeriodKey", text[text.IndexOf("ApprovalState", StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Лічильники_переліку_не_рахують_MissingInputs_поданого_місяця_і_не_читають_проблем()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202708);
        await SeedMissingInputsAsync(f, submitted: true);
        await using (var seed = f.Builder.CreateContext())
        {
            seed.DocumentSheets.Add(new DocumentSheet(f.Document.DocumentId, f.Document.SheetDefId));
            // Підсумок перевірки поданого місяця: помилок немає, лише попередження (Warn не блокує подання, P-1129-MONTHWARN).
            seed.ValidationResults.Add(new ValidationResult(f.Document.DocumentId, f.Period, T0, 0, 7, 0, "[]"));
            await seed.SaveChangesAsync();
        }

        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var store = new DocumentListSummaryStore(db);

        var summary = await store.SummarizeAsync(
            f.Document.ProjectId, f.Period, [f.Document.ProjectId], restrictions: null, currentUserId: null, CancellationToken.None);

        Assert.Equal((1, 0), (summary.Submitted, summary.WithIssues));
        Assert.DoesNotContain(recorder.Texts, t => t.Contains("CalculationIssue", StringComparison.Ordinal));
    }

    /// <summary>Рядок «бракує входів» по таблиці документа (шлях запису — той самий <c>ReplaceAsync</c>) і стан аркуша.</summary>
    private async Task SeedMissingInputsAsync(PurgeStand f, bool submitted)
    {
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var table = f.Document.TableInstanceId;
        await new CalculationIssueStore(db, new TestClock(T0)).ReplaceAsync(
            run, [table],
            [new CalculationIssueInput(table, 1, "R1", f.MethodologyId, ICalculationIssueStore.MissingInputs)],
            CancellationToken.None);
        if (submitted)
        {
            var state = new ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Period);
            state.Submit(1, T0);
            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync();
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        private readonly List<string> _texts = [];

        public IReadOnlyList<string> Texts
        {
            get
            {
                lock (_texts)
                {
                    return [.. _texts];
                }
            }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (_texts)
            {
                _texts.Add(command.CommandText);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
