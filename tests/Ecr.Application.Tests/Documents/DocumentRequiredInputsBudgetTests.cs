// tests/Ecr.Application.Tests/Documents/DocumentRequiredInputsBudgetTests.cs
using Ecr.Application.Documents.RequiredInputs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ perf-missing-inputs-panel (огляд L, M3): відповідь документа обмежена стелею комірок РАЗОМ — таблиці беруть місце по черзі,
/// таблиця, якій не лишилось місця, — з ознакою <c>Truncated</c> (клієнт читає її як «перевірено не до кінця»), <c>Total</c> повний.
/// </summary>
/// <remarks>Мутація: у <c>WithinBudget</c> не віднімати взяте (кожній таблиці — повна стеля) — червоний.</remarks>
public sealed class DocumentRequiredInputsBudgetTests
{
    private static Func<int, RequiredInputsDto> Table(long id, int visible)
        => maxCells =>
        {
            var cells = Enumerable.Range(1, visible)
                .Select(i => new RequiredInputCellDto($"R{i}", "C", RequiredInputLevels.Block, [], "m"))
                .ToList();
            return new RequiredInputsDto(id, [.. cells.Take(maxCells)], visible, Truncated: visible > maxCells);
        };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Стеля_документа_ділиться_між_таблицями_по_черзі_решта_позначена_обрізаною()
    {
        var result = GetDocumentRequiredInputsHandler.WithinBudget([Table(1, 4), Table(2, 4), Table(3, 0), Table(4, 4)], budget: 6);

        Assert.Equal(
            ["1:4/4:False", "2:2/4:True", "3:0/0:False", "4:0/4:True"],
            result.Select(t => $"{t.TableInstanceId}:{t.Cells.Count}/{t.Total}:{t.Truncated}"));
        Assert.Equal(6, result.Sum(t => t.Cells.Count));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Кожна_таблиця_ще_й_до_власної_стелі()
    {
        var result = GetDocumentRequiredInputsHandler.WithinBudget(
            [Table(1, GetRequiredInputsHandler.MaxCells + 1)], GetDocumentRequiredInputsHandler.MaxDocumentCells);

        var only = Assert.Single(result);
        Assert.Equal(GetRequiredInputsHandler.MaxCells, only.Cells.Count);
        Assert.True(only.Truncated);
    }
}
