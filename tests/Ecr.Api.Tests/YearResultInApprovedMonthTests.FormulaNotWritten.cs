// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.FormulaNotWritten.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// A column of the whole year is edited in January, and the script of May takes only a formula of it. May is refused all the time until it is
    /// calculated again: while the job of the formula waits, because a job of the document holds the year (<c>SourceCascadePendingGate</c>), and after the
    /// formula is written, because the results are old.
    /// </summary>
    /// <remarks>
    /// The first refusal does not come from a mark: it is the same without the formulas in <c>ReaderMonthMarks.OnInputsWrittenAsync</c>.
    /// </remarks>
    /// <param name="read">
    /// From where the script takes the formula: from the table that is edited, from another table whose formula reads that one, from its own row.
    /// </param>
    [Theory]
    [Trait("Finding", "F343")]
    [InlineData("table")]
    [InlineData("other table")]
    [InlineData("own row")]
    public async Task A_month_that_reads_a_formula_is_not_submitted_before_the_formula_is_written(string read)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AddDoubledColumnAsync(w);
        var ownRow = read == "own row";
        var reader = await AddReaderOfFormulaAsync(w, read);
        var gate = new FormulaGate();
        using var app = AppWith(gate);
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        await PatchCommonAsync(app, worker, w, "TYPED", 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        Assert.Equal((2m, 3m), (await DoubledAsync(worker, w), await ReadAsync()));

        gate.Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await SendCommonAsync(app, worker, w, "TYPED", 5m);
            var early = await SubmitMayAsync(worker, w, reader);

            Assert.Equal(2m, await DoubledAsync(worker, w));
            AssertRefused(early, "err.ECR-SUB-4221.ownRecalculationPending");
        }
        finally
        {
            gate.Open.SetResult();
        }

        await DrainAsync(app, w);
        Assert.Equal((10m, 3m), (await DoubledAsync(worker, w), await ReadAsync()));
        AssertRefused(await SubmitMayAsync(worker, w, reader), "err.ECR-SUB-4221.stale");

        await RecalculateSheetAsync(app, worker, w, null);
        Assert.Equal((10m, 11m), (await DoubledAsync(worker, w), await ReadAsync()));
        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");

        async Task<decimal?> ReadAsync() => ownRow ? (await NumbersOfMayAsync(w)).First : (await NumbersOfMayAsync(w)).Second;
    }

    /// <summary>
    /// The same edit, but the job of the formula fails for good: nothing holds the year any more, the formula keeps its old number, and the edit itself has
    /// marked nothing. Then the failed job marks May (<c>FailedFormulaJobMarks</c>), and the submission is refused until the document is calculated again.
    /// Mutation: <c>ReaderMonthMarks.SpoilAsync</c> without the common columns that formulas write - May is submitted with the old number.
    /// </summary>
    /// <param name="read">As in <see cref="A_month_that_reads_a_formula_is_not_submitted_before_the_formula_is_written"/>.</param>
    [Theory]
    [Trait("Finding", "F338")]
    [InlineData("table")]
    [InlineData("other table")]
    [InlineData("own row")]
    public async Task A_month_that_reads_a_formula_is_not_submitted_after_the_job_of_the_formula_failed(string read)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AddDoubledColumnAsync(w);
        var reader = await AddReaderOfFormulaAsync(w, read);
        var gate = new FormulaGate();
        using var app = AppWith(gate);
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        await PatchCommonAsync(app, worker, w, "TYPED", 1m);
        await RecalculateSheetAsync(app, worker, w, null);

        gate.Fails = true;
        await PatchCommonAsync(app, worker, w, "TYPED", 5m);
        gate.Fails = false;

        Assert.True(gate.Failed > 0, "The job of the formula did not run.");
        Assert.Equal(2m, await DoubledAsync(worker, w));
        AssertRefused(await SubmitMayAsync(worker, w, reader), "err.ECR-SUB-4221.stale");

        await RecalculateSheetAsync(app, worker, w, null);
        Assert.Equal(10m, await DoubledAsync(worker, w));
        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
    }

    private static void AssertRefused((HttpStatusCode Status, string Body) answer, string key)
        => Assert.True(
            answer.Status == HttpStatusCode.UnprocessableEntity && answer.Body.Contains(key, StringComparison.Ordinal),
            $"expected 422 {key}: {(int)answer.Status} {answer.Body}");

    /// <summary>The sheet whose result of May takes a formula of TYPED.</summary>
    private static async Task<int> AddReaderOfFormulaAsync(World w, string read) => read switch
    {
        "table" => await AddReaderSheetAsync(w, "DBL"),
        "other table" => await AddReaderSheetAsync(w, "XT2", await AddOtherTableAsync(w)),
        _ => await ReadDoubledInOwnRowAsync(w),
    };

    private EcrApiFactory AppWith(FormulaGate gate) => new(sql)
    {
        Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = "false" },
        ExtraServices = services =>
        {
            services.AddSingleton(gate);
            services.AddScoped<FormulaRecalculationJob>();
            services.AddScoped<IFormulaRecalculationJob, GatedFormulaJob>();
        },
    };

    /// <summary>A result of May in the first sheet: DBL of its own row, plus one.</summary>
    private static async Task<int> ReadDoubledInOwnRowAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var ofMay = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("P_M05"), Name("P"), 36, CellDataType.Calculated);
        ofMay.SetMonth(true, 5);
        db.ColumnDefs.Add(ofMay);
        await db.SaveChangesAsync();
        var table = await db.TableDefs.Where(t => t.Id == w.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        var methodology = await PublishAsync(db, $"rows from {table};\noutput P: kg = row.DBL + 1;", "P", ofMay);

        // As the product records it at publication; what is not recorded could be any column, and the edited one would be enough.
        var version = await db.MethodologyVersions.Where(v => v.MethodologyId == methodology).Select(v => v.Id).SingleAsync();
        db.MethodologyReadFields.AddRange(
            new MethodologyReadField(version, MethodologyReadField.RecordedMarker, otherMonths: false),
            new MethodologyReadField(version, "DBL", otherMonths: false));
        await db.SaveChangesAsync();
        return w.Doc.SheetDefId;
    }

    /// <summary>A second table of the first sheet with a column of the whole year: XT2 = TYPED of the first table * 2.</summary>
    private static async Task<int> AddOtherTableAsync(World w)
    {
        var table = await w.Builder.AddTableAsync(w.Doc, TableLayoutKind.MonthsInColumns, monthColumns: 0, columnCount: 1, rowCount: 1);
        await w.Builder.AddPeriodInstanceAsync(table, new PeriodKey(Period(5)));
        await using var db = w.Builder.CreateContext();
        var month = new ColumnDef(table.TableDefId, EcrCode.Create("N_M05"), Name("N"), 15, CellDataType.Decimal);
        month.SetMonth(true, 5);
        var doubled = new ColumnDef(table.TableDefId, EcrCode.Create("XT2"), Name("XT2"), 16, CellDataType.Decimal);
        db.ColumnDefs.AddRange(month, doubled);
        await db.SaveChangesAsync();
        var typed = await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId && c.Code == "TYPED").Select(c => c.Id).SingleAsync();
        var read = await db.TableDefs.Where(t => t.Id == w.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        await AddFormulaAsync(db, w, doubled, $"[{w.Doc.SheetCode}].[{read}].[{w.RowKey}].[TYPED] * 2", typed, w.RowKey);
        return table.TableDefId;
    }

    private static async Task<decimal?> DoubledAsync(HttpClient client, World w) => Value(await RowAsync(client, w, w.Inputs[1], w.RowKey), "DBL");

    /// <summary>Two columns of the whole year in the first sheet: TYPED, and DBL = TYPED * 2.</summary>
    private static async Task AddDoubledColumnAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var typed = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("TYPED"), Name("TYPED"), 10, CellDataType.Decimal);
        var doubled = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("DBL"), Name("DBL"), 11, CellDataType.Decimal);
        db.ColumnDefs.AddRange(typed, doubled);
        await db.SaveChangesAsync();

        await AddFormulaAsync(db, w, doubled, "[TYPED] * 2", typed.Id, rowKey: null);
    }

    private static async Task AddFormulaAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, World w, ColumnDef target, string text, int readColumnId, string? rowKey)
    {
        var status = await db.TemplateVersions.Where(v => v.Id == w.Doc.TemplateVersionId).Select(v => v.Status).SingleAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {w.Doc.TemplateVersionId}");
        var formula = new FormulaDef(target.TableDefId, FormulaScope.Column, text, ExpressionDialect.Template);
        formula.AssignColumn(target.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, w.Doc.TableDefId, rowKey, readColumnId, filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = {(int)status} WHERE Id = {w.Doc.TemplateVersionId}");
    }

    /// <summary>Holds the job of the formulas while <see cref="Open"/> has not ended, or lets it fail.</summary>
    private sealed class FormulaGate
    {
        private int _failed;

        public TaskCompletionSource? Open { get; set; }

        /// <summary>Every job fails, with an error that is not tried again.</summary>
        public bool Fails { get; set; }

        /// <summary>How many have failed.</summary>
        public int Failed => _failed;

        public void Fail()
        {
            Interlocked.Increment(ref _failed);
            throw new InsufficientExecutionStackException("The job of the formulas fails for good.");
        }
    }

    private sealed class GatedFormulaJob(FormulaRecalculationJob job, FormulaGate gate) : IFormulaRecalculationJob
    {
        /// <inheritdoc />
        public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            if (gate.Open is { } open)
            {
                await open.Task.WaitAsync(ct);
            }

            if (gate.Fails)
            {
                gate.Fail();
            }

            await job.ExecuteAsync(payload, progress, ct);
        }
    }
}
