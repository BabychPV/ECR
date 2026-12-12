// tests/Ecr.Calculations.Tests/Scripting/CalcSubjectEvaluatorTests.cs
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ integ-flert-methodologies (огляд #1091): рядок суб'єкта, відхилений правилом (<c>reject when</c>), — не нулі й не падіння
/// прогону: рядок без значень, причина з ключем рядка в <see cref="CalcSubjectEvaluation.Rejections"/>, решта рахується.
/// Дата рядка джерела — аргумент-дата (<c>ValueDate</c>), не текст.
/// </summary>
public sealed class CalcSubjectEvaluatorTests
{
    private const string Text = "rows from SUBJ;\nreject when row.V < 0;\noutput Y: kg = row.V * 2;\n";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public async Task Відхилений_рядок__без_значень_з_причиною__решта_рахується()
    {
        var evaluation = await EvaluateAsync(("A", 5m), ("B", -1m), ("C", 0.5m));

        var rejection = Assert.Single(evaluation.Rejections);
        Assert.Equal("B", rejection.RowKey);
        Assert.False(string.IsNullOrWhiteSpace(rejection.Reason));
        Assert.Equal(1, evaluation.RowsRejected);
        Assert.Empty(evaluation.Outputs.Single(o => o.SourceRowKey == "B").Values);
        Assert.Equal(10m, evaluation.Outputs.Single(o => o.SourceRowKey == "A").Values.Single(v => v.OutputCode == "Y").Value);
        Assert.Equal(1m, evaluation.Outputs.Single(o => o.SourceRowKey == "C").Values.Single(v => v.OutputCode == "Y").Value);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public async Task Усі_рядки_відхилено__кожен_із_причиною()
    {
        var evaluation = await EvaluateAsync(("A", -5m), ("B", -1m));

        Assert.Equal(["A", "B"], evaluation.Rejections.Select(r => r.RowKey));
        Assert.All(evaluation.Outputs, o => Assert.Empty(o.Values));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Дата_джерела__аргумент_дата_без_тексту()
    {
        var at = new DateTime(2026, 3, 9, 16, 20, 0, DateTimeKind.Unspecified);

        var fromDateTime = RunCalcSubjectHandler.Argument("StartTime", at);
        var fromOffset = RunCalcSubjectHandler.Argument("StartTime", new DateTimeOffset(at, TimeSpan.FromHours(5)));
        var fromDateOnly = RunCalcSubjectHandler.Argument("Day", DateOnly.FromDateTime(at));

        Assert.Equal(at, fromDateTime.ValueDate);
        Assert.Null(fromDateTime.ValueString);
        Assert.Null(fromDateTime.Value);
        Assert.Equal(at, fromOffset.ValueDate);
        Assert.Null(fromOffset.ValueString);
        Assert.Equal(at.Date, fromDateOnly.ValueDate);
        Assert.Null(fromDateOnly.ValueString);
        Assert.Equal("abc", RunCalcSubjectHandler.Argument("Name", "abc").ValueString);
        Assert.Equal(3m, RunCalcSubjectHandler.Argument("N", 3).Value);
    }

    private static async Task<CalcSubjectEvaluation> EvaluateAsync(params (string Key, decimal V)[] rows)
    {
        var stand = new ScriptStand(Text, NumericMode.Legacy);
        var version = new MethodologyVersion(ScriptStand.MethodologyId, "1.0", CalculationLevel.Configuration, 1, DateTime.UnixEpoch, MethodologyEngine.Script);
        version.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(Text, Ecr.Scripting.ScriptCompiler.Hash(Text));
        version.Publish(1, "test", new DateOnly(2026, 1, 1), testsPassed: true, DateTime.UnixEpoch);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(version, ScriptStand.VersionId);
        stand.Store.GetPublishedVersionsAsync(ScriptStand.MethodologyId, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<MethodologyVersion>)[version]);

        var periodKey = 202603;
        var request = new CalcSubjectEvaluationRequest(
            ScriptStand.MethodologyId,
            periodKey,
            RunCalcSubjectHandler.Bounds(periodKey),
            null,
            [.. rows.Select(r => new CalcSubjectRow(
                r.Key,
                new DateOnly(2026, 3, 9),
                [RunCalcSubjectHandler.Argument("V", r.V)]))]);
        return await new CalcSubjectEvaluator(stand.Store, stand.Module).EvaluateAsync(request, CancellationToken.None);
    }
}
