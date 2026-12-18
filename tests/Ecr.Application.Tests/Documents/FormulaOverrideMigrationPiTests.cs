using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ D-603 (крок 5) × D-497: перенос версії лишає ручне значення замість PI з видом і прив'язкою (рядок позначки лише
/// міняє колонку): це не «колонка без формули» (значення не стає звичайним введеним) і не втрата — крім випадку, коли
/// цільову комірку рахує формула або колонки в цілі немає.
/// </summary>
/// <remarks>
/// Мутація (локально): прибрати гілку <c>SourceKind == Pi</c> у <c>FormulaOverrideMigration.Unformulated</c> — червоніє
/// «PI не стає введеним» (позначку зняв би перенос як «Version migration: no formula»).
/// </remarks>
public sealed class FormulaOverrideMigrationPiTests
{
    private const int Period = 202601;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-603")]
    public void Ручне_значення_замість_PI_переїжджає_як_є()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 2 };
        var sheet = builder.Sheet("S");
        var table = builder.Table(sheet, "T");
        var month = builder.Column(table, "M1", CellDataType.Decimal);
        var calculated = builder.Column(table, "F", CellDataType.Calculated);
        builder.Row(table, "R1", 1);
        builder.Formula(table, "1 + 1", column: calculated).SetAllowManualOverride(true);
        var target = builder.Build();

        var kept = Mark(month.Id);
        var onFormula = Mark(calculated.Id);
        var gone = Mark(9999);
        IReadOnlyList<ProjectFormulaOverride> marks = [kept, onFormula, gone];

        int? Same(int column) => target.ColumnsById.ContainsKey(column) ? column : null;

        var lost = FormulaOverrideMigration.Lost(marks, Same, target);
        var unformulated = FormulaOverrideMigration.Unformulated(marks, Same, target);

        // Ціль рахує формула чи колонки немає — втрата; місячна колонка вводу — позначка PI лишається.
        Assert.Equal([calculated.Id, 9999], lost.Select(m => m.Address.ColumnDefId).Order().ToArray());
        Assert.Empty(unformulated);
    }

    private static ProjectFormulaOverride Mark(int columnId)
        => new(new CellAddress(new PeriodKey(Period), 1001, columnId), 1, "R1", "5", CellOverrideSourceKind.Pi);
}
