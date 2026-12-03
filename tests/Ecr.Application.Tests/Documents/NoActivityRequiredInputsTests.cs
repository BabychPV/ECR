using Ecr.Application.Calculations;
using Ecr.Application.Documents.RequiredInputs;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ integ-missing-inputs-optional AC-2 (P-1203-MISSING-INPUTS-NOT-ERROR): рядок БЕЗ місячних даних (усі місячні входи методології
/// порожні) не має вимог за місячними комірками з жодного джерела, а порожній тип/атрибут із вимогою (заведеною чи виведеною) —
/// лише нейтральна підказка Info (не блокує, не рахується). З місячними даними — як доти (тип Block, місячний Warn).
/// </summary>
/// <remarks>Мутація: у <c>EvaluateRow</c> прибрати гілку <c>noActivity</c> - червоніє «без_місячних_даних».</remarks>
public sealed class NoActivityRequiredInputsTests
{
    private const int TypeColumn = 20;
    private const int MonthA = 21;
    private const int MonthB = 22;

    private static ApplicableMethodology Methodology() => new(
        "ECW_X",
        [],
        [
            new LocalizedRequiredInput(TypeColumn, TypeColumn, true, RequiredInputSeverity.Block, null, Derived: true),
            new LocalizedRequiredInput(MonthA, MonthA, true, RequiredInputSeverity.Warn, null, Derived: true, ByMonth: true),
            new LocalizedRequiredInput(MonthB, MonthB, true, RequiredInputSeverity.Warn, null, Derived: true, ByMonth: true),
        ],
        null,
        MatchesEveryRow: true);

    private static List<Ecr.Application.Validation.ValidationMessage> Evaluate(params int[] filled)
    {
        var applicable = Methodology();
        var collector = MethodologyRequiredInputs.EvaluateRow(
            [applicable], [TypeColumn, MonthA, MonthB], _ => null, id => filled.Contains(id), humanBatch: true);
        return [.. collector.Messages(1, new Dictionary<int, ColumnDef>(), "R1", "en")];
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Рядок_без_місячних_даних_має_лише_нейтральну_підказку_на_типі()
    {
        var messages = Evaluate();

        var only = Assert.Single(messages);
        Assert.Equal(TypeColumn.ToString(System.Globalization.CultureInfo.InvariantCulture), only.ColumnCode);
        Assert.Equal(ValidationSeverity.Info, only.Severity);
        Assert.False(only.BlocksSave);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Тип_заповнений_без_місячних_даних_нічого_не_вимагає()
    {
        Assert.Empty(Evaluate(TypeColumn));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void З_частиною_місячних_даних_тип_Block_а_порожній_місяць_Warn()
    {
        var messages = Evaluate(MonthA);

        Assert.Equal(2, messages.Count);
        Assert.Equal(ValidationSeverity.Error, messages.Single(m => m.ColumnCode == "20").Severity);
        Assert.Equal(ValidationSeverity.Warning, messages.Single(m => m.ColumnCode == "22").Severity);
    }
}