// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.MonthByTable.cs
using System.Net;
using Ecr.Application.Ports;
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
    /// The script of May takes a column of January from a table it reads by name, and January changes. May is never submitted with the old number: it is
    /// calculated again after the edit, or refused if that is switched off or the formula was not worked out.
    /// Mutations: <c>ReaderMonthMarks.MarkByTablesAsync</c> that does nothing - every refusal is red; <c>EditAutoRecalculation</c> without the months of
    /// tables - the two cases that are calculated are red.
    /// </summary>
    /// <param name="how">What gives January its number.</param>
    /// <param name="auto">The recalculation after an edit is on, as the product has it.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("formula", false)]
    [InlineData("formula", true)]
    [InlineData("failed formula", false)]
    [InlineData("failed formula", true)]
    [InlineData("typed", false)]
    [InlineData("typed", true)]
    public async Task May_that_takes_January_from_a_table_read_by_name_is_not_submitted_with_the_old_number(string how, bool auto)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await using (var db = w.Builder.CreateContext())
        {
            var typed = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("T_M01"), Name("T"), 10, CellDataType.Decimal);
            typed.SetMonth(true, 1);
            var formula = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("N_M01"), Name("N"), 11, CellDataType.Decimal);
            formula.SetMonth(true, 1);
            db.ColumnDefs.AddRange(typed, formula);
            await db.SaveChangesAsync();
            await AddFormulaAsync(db, w, formula, "[T_M01] * 2", typed.Id, rowKey: null);
        }

        var reader = await AddReaderSheetAsync(w, how == "typed" ? "T[1]" : "N[1]");
        var gate = new FormulaGate();
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = auto ? "true" : "false" },
            ExtraServices = services =>
            {
                services.AddSingleton(gate);
                services.AddScoped<FormulaRecalculationJob>();
                services.AddScoped<IFormulaRecalculationJob, GatedFormulaJob>();
            },
        };
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        await PatchCommonAsync(app, worker, w, "T_M01", 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        var (old, right) = how == "typed" ? (2m, 6m) : (3m, 11m);
        Assert.Equal(old, (await NumbersOfMayAsync(w)).Second);

        gate.Fails = how == "failed formula";
        await PatchCommonAsync(app, worker, w, "T_M01", 5m);
        gate.Fails = false;
        Assert.Equal(how == "failed formula", gate.Failed > 0);

        if (!auto || how == "failed formula")
        {
            Assert.Equal(old, (await NumbersOfMayAsync(w)).Second);
            AssertRefused(await SubmitMayAsync(worker, w, reader), "err.ECR-SUB-4221.stale");
            await RecalculateSheetAsync(app, worker, w, null);
        }

        Assert.Equal(right, (await NumbersOfMayAsync(w)).Second);
        var submitted = await SubmitMayAsync(worker, w, reader);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
    }
}
