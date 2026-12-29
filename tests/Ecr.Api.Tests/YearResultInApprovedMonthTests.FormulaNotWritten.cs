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
    /// A column of the whole year is edited in January, and the script of May takes only its formula from the table. May is refused from the edit
    /// on, not from the moment the job has written the formula. Mutation: <c>ReaderMonthMarks.CommonColumnsAsync</c> without the formulas of the
    /// table - May is submitted with the old number.
    /// </summary>
    [Fact]
    [Trait("Finding", "F338")]
    public async Task A_month_that_reads_a_formula_is_not_submitted_before_the_formula_is_written()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AddDoubledColumnAsync(w);
        var reader = await AddReaderSheetAsync(w, "DBL");
        var gate = new FormulaGate();
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = "false" },
            ExtraServices = services =>
            {
                services.AddSingleton(gate);
                services.AddScoped<FormulaRecalculationJob>();
                services.AddScoped<IFormulaRecalculationJob, GatedFormulaJob>();
            },
        };
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        await PatchCommonAsync(app, worker, w, "TYPED", 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        Assert.Equal((2m, 3m), (await DoubledAsync(worker, w), (await NumbersOfMayAsync(w)).Second));

        gate.Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await SendCommonAsync(app, worker, w, "TYPED", 5m);
            var early = await SubmitMayAsync(worker, w, reader);

            Assert.Equal(2m, await DoubledAsync(worker, w));
            Assert.True(early.Status == HttpStatusCode.UnprocessableEntity, $"{(int)early.Status} {early.Body}");
            Assert.Contains("err.ECR-SUB-4221.stale", early.Body, StringComparison.Ordinal);
        }
        finally
        {
            gate.Open.SetResult();
        }

        await DrainAsync(app, w);
        await RecalculateSheetAsync(app, worker, w, null);
        Assert.Equal((10m, 11m), (await DoubledAsync(worker, w), (await NumbersOfMayAsync(w)).Second));
        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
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

        var status = await db.TemplateVersions.Where(v => v.Id == w.Doc.TemplateVersionId).Select(v => v.Status).SingleAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {w.Doc.TemplateVersionId}");
        var formula = new FormulaDef(w.Doc.TableDefId, FormulaScope.Column, "[TYPED] * 2", ExpressionDialect.Template);
        formula.AssignColumn(doubled.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, w.Doc.TableDefId, rowKey: null, typed.Id, filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = {(int)status} WHERE Id = {w.Doc.TemplateVersionId}");
    }

    /// <summary>Holds the job of the formulas while <see cref="Open"/> has not ended.</summary>
    private sealed class FormulaGate
    {
        public TaskCompletionSource? Open { get; set; }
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

            await job.ExecuteAsync(payload, progress, ct);
        }
    }
}
