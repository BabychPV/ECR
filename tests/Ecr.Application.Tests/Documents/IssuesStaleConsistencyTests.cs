// tests/Ecr.Application.Tests/Documents/IssuesStaleConsistencyTests.cs
using Ecr.Application.Validation;
using Ecr.Application.Errors;
using Ecr.Domain.Errors;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ integ-issues-stale-consistency: «результати застарілі» однаково в Issues, calc-status і Submit.
/// AC-3 — знахідка «результати застарілі»
/// рівня аркуша: читач, що бачить БУДЬ-ЯКУ таблицю аркуша, її бачить; без жодної — знеособлене.
/// </summary>
/// <remarks>
/// Мутації (локально): AC-3 — у
/// <c>HiddenValidationIssues.ForViewer</c> брати лише <c>sheetTables[0]</c> (або не знімати <c>sheetTableIds</c>).
/// </remarks>
public sealed class IssuesStaleConsistencyTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-VALIDATION-ISSUES-IDEAL")]
    public void Знахідка_аркуша_видима_читачеві_що_бачить_будь_яку_не_лише_першу_таблицю()
    {
        var stale = SheetStale(41, 42, 43);

        var shown = HiddenValidationIssues.ForViewer([stale], m => m.TableDefId == 43);

        var only = Assert.Single(shown);
        Assert.False(HiddenValidationIssues.IsPlaceholder(only));
        Assert.Equal(43, only.TableDefId);
        Assert.Equal(SubmitStaleKey, only.MessageKey);
        // Ідентифікатори решти таблиць аркуша клієнтові не віддаються.
        Assert.DoesNotContain(HiddenValidationIssues.SheetTablesParam, only.Params!.Keys);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-VALIDATION-ISSUES-IDEAL")]
    public void Читач_першої_таблиці_бачить_знахідку_на_ній_а_читач_без_жодної_таблиці_аркуша_знеособлене()
    {
        var stale = SheetStale(41, 42, 43);

        var first = Assert.Single(HiddenValidationIssues.ForViewer([stale], m => m.TableDefId == 41));
        Assert.Equal(41, first.TableDefId);

        var none = Assert.Single(HiddenValidationIssues.ForViewer([stale], m => m.TableDefId == 99));
        Assert.True(HiddenValidationIssues.IsPlaceholder(none));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-VALIDATION-ISSUES-IDEAL")]
    public void Збережена_раніше_знахідка_без_переліку_таблиць_прикріплена_до_своєї_таблиці_як_було()
    {
        var legacy = HiddenValidationIssues.FromSubmitRefusal(StaleRefusal(), 41);

        Assert.True(HiddenValidationIssues.IsPlaceholder(Assert.Single(HiddenValidationIssues.ForViewer([legacy], m => m.TableDefId == 43))));
        Assert.Equal(41, Assert.Single(HiddenValidationIssues.ForViewer([legacy], m => m.TableDefId == 41)).TableDefId);
    }

    private const string SubmitStaleKey = "err.ECR-SUB-4221.staleMethodologyResults";

    private static ValidationMessage SheetStale(params int[] tables) => HiddenValidationIssues.FromSheetRefusal(StaleRefusal(), tables);

    private static BusinessRuleException StaleRefusal() => new(
        ErrorCodes.SubmitBlocked, "stale", new Dictionary<string, object?> { ["messageKey"] = SubmitStaleKey });

}
