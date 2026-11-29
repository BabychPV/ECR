using System.Text.Json;
using Ecr.Application.Validation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Validation;

/// <summary>
/// ✎ D-584 (живий прохід 28.11): Issues клієнта казав «Land_Status is empty» (код колонки) для зауваження збереженої
/// перевірки, а щойно сітка змонтувалась — «Status is empty». Заголовок колонки тепер приходить разом із зауваженням,
/// мовою читача, і НЕ пишеться в збережений підсумок.
/// </summary>
public sealed class ValidationColumnHeadersTests
{
    private const int Table = 31;

    [Fact]
    public void Заголовок_колонки_мовою_читача_а_повідомлення_без_колонки_чи_чужої_таблиці_без_змін()
    {
        var snapshot = Snapshot();
        var messages = new[]
        {
            Message(Table, "Land_Status"),
            Message(Table, null),
            Message(99, "Land_Status"),
            Message(Table, "Gone"),
        };

        var shown = ValidationColumnHeaders.With(messages, snapshot, "ru");

        Assert.Equal("Статус", shown[0].ColumnHeader);
        Assert.Null(shown[1].ColumnHeader);
        Assert.Null(shown[2].ColumnHeader);
        Assert.Null(shown[3].ColumnHeader);
        Assert.Equal("Status", ValidationColumnHeaders.With(messages, snapshot, "en")[0].ColumnHeader);
    }

    [Fact]
    public void Без_заголовка_ColumnHeader_у_збережений_JSON_не_пишеться()
    {
        var json = JsonSerializer.Serialize(new List<ValidationMessage> { Message(Table, "Land_Status") });

        Assert.DoesNotContain("ColumnHeader", json, StringComparison.Ordinal);
    }

    private static ValidationMessage Message(int table, string? column)
        => new(ValidationSeverity.Warning, "ECR-CALC-0437", "m", table, "R1", column, BlocksSave: false, Methodologies: ["ECW_C06_01"]);

    private static TemplateVersionSnapshot Snapshot()
    {
        var sheet = new SheetDef(1, EcrCode.Create("SA"), Text("A"), 1);
        SetId(sheet, 1);
        var table = new TableDef(1, EcrCode.Create("T1"), Text("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, Table);
        var column = new ColumnDef(
            Table, EcrCode.Create("Land_Status"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Status", ["ru"] = "Статус" }), 1, CellDataType.String);
        SetId(column, 7);
        table.AddColumn(column);
        sheet.AddTable(table);

        return new TemplateVersionSnapshot(1, 0, [sheet], new Dictionary<int, ColumnDef> { [7] = column }, new Dictionary<(int, string), RowDef>());
    }

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T e, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(e, id);
}
