// tests/Ecr.Infrastructure.Tests/Persistence/RequiredInputsSubmittedQueryShapeTests.cs
using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ b29 required-inputs-server (P-1202-REQUIRED-SUBMITTED-NO-MARKS): форма й значення читань, що мають мовчати про «бракує
/// входів» поданого місяця. Читання проблем — один запит із перевіркою стану цього ж аркуша й періоду (ключ партиції в
/// предикаті); перелік документів і «З зауваженнями» (<see cref="DocumentListSummaryStore"/>) «бракує входів» поданого місяця не
/// рахують — ні проблем розрахунку, ні збережених попереджень <c>ECR-CALC-0437</c>, у жодній розкладці.
/// </summary>
/// <remarks>
/// Мутації: прибрати умову стану з <c>CalculationIssueStore.ListAsync</c> — перший тест червоний (форма) і
/// <c>CalculationIssueStoreTests</c> (значення); прибрати умову стану з <c>DocumentIssueCounts</c> (проблем чи знахідок) — другий
/// тест червоний.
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
        Assert.Equal(2, recorder.Texts.Count);

        // 1. The list itself: the state of the sheet in this month decides whether missing inputs are returned.
        var list = Assert.Single(recorder.Texts, t => !t.Contains("@lateDocuments", StringComparison.Ordinal));
        Assert.Contains("CalculationIssue", list, StringComparison.Ordinal);
        Assert.Contains("ApprovalState", list, StringComparison.Ordinal);
        Assert.Contains("PeriodKey", list[list.IndexOf("ApprovalState", StringComparison.Ordinal)..], StringComparison.Ordinal);

        // 2. Which first months of the year are approved: none, so their results are not asked about.
        var approved = Assert.Single(recorder.Texts, t => t.Contains("@lateDocuments", StringComparison.Ordinal));
        Assert.DoesNotContain("CalculationIssue", approved, StringComparison.Ordinal);

        // The question about them (LateRowYearResults, OutdatedYearResults) looks into the issues at one place, to leave out a column that has
        // an entry of a held number. An issue is never returned from there, so no missing input either.
        var ofYear = LateRowYearResults.ListWithOutdatedSql;
        Assert.Single(Regex.Matches(ofYear, "CalculationIssue"));
        Assert.Matches(
            $@"NOT EXISTS \(SELECT 1 FROM calc\.CalculationIssue h\s+WHERE [^()]*h\.Kind = N'{CalculationIssue.YearResultHeldKind}'[^()]*\)", ofYear);
    }

    [Theory]
    [InlineData(202708, 0)]
    [InlineData(202808, 1)]
    public async Task Лічильники_переліку_не_рахують_MissingInputs_поданого_місяця(int period, int layout)
    {
        var f = await PurgeKit.ArrangeAsync(sql, period);
        await SeedMissingInputsAsync(f, submitted: true);
        await using (var seed = f.Builder.CreateContext())
        {
            seed.DocumentSheets.Add(new DocumentSheet(f.Document.DocumentId, f.Document.SheetDefId));

            // Підсумок перевірки поданого місяця: помилок немає, лише 7 «бракує входу» (Warn не блокує подання, P-1129-MONTHWARN).
            seed.ValidationResults.Add(new ValidationResult(
                f.Document.DocumentId, f.Period, T0, 0, 7, 0,
                JsonSerializer.Serialize(Enumerable.Range(1, 7).Select(i => new ValidationMessage(
                    ValidationSeverity.Warning, "ECR-CALC-0437", "synthetic", f.Document.TableDefId, $"R{i}", "C1", false)))));
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {layout} WHERE Id = {f.Document.TemplateVersionId}");
        }

        await using var db = sql.CreateContext();
        var store = new DocumentListSummaryStore(db);

        var summary = await store.SummarizeAsync(
            f.Document.ProjectId, f.Period, [f.Document.ProjectId], restrictions: null, currentUserId: null, CancellationToken.None);

        Assert.Equal((1, 0), (summary.Submitted, summary.WithIssues));
        Assert.Equal((0, 0), await RowAsync(f));

        // Повернули в чернетку — ті самі 7 попереджень рахуються знову (рядок R1 — одне: порожній вхід, а не ще й проблема розрахунку).
        var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == f.Document.DocumentId);
        state.Reject(1, "synthetic", T0);
        await db.SaveChangesAsync();
        Assert.Equal((0, 7), await RowAsync(f));
    }

    private async Task<(int? Errors, int? Warnings)> RowAsync(PurgeStand f)
    {
        await using var db = sql.CreateContext();
        var page = await new DocumentStore(db).ListAsync(
            f.Document.ProjectId, new PeriodKeyFilter(f.Period), default, new CursorRequest(200), [f.Document.ProjectId],
            CancellationToken.None);
        var row = page.Items.Single(i => i.Id == f.Document.DocumentId);
        return (row.ErrorCount, row.WarningCount);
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
