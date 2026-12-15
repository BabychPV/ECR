using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Validation;

/// <summary>
/// ✎ fx-issues-counters-1215 (людина, live b74): на аркуші видно порожню обов'язкову комірку, а Issues «This sheet (0)».
/// Корінь на сервері: у комірці лежав <c>''</c> з <c>IsEmpty = 0</c> — сервер рахував її заповненою, сітка — порожньою.
/// Тепер одне правило: текст із самих пробілів — «значення немає» на читанні (перевірка обов'язкових) і на записі
/// (PATCH стирає, сховище нормалізує).
/// </summary>
/// <remarks>
/// Параметризовано: випадок людини (текстова колонка опису, січень) і інша таблиця/колонка/період (код рядка, липень),
/// а також різні види «пробілів». ⛔ Без фіксу червоні: <c>''</c> читалося як заповнене.
/// </remarks>
public sealed class BlankTextIsEmptyTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static TheoryData<int, string, int, string> Cases() => new()
    {
        // таблиця, колонка, період, «порожній» текст
        { 11, "DESCRIPTION", 202601, "" },
        { 11, "DESCRIPTION", 202601, "   " },
        { 27, "ROW_CODE", 202607, "\t " },
        { 27, "ROW_CODE", 202607, " " },
    };

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [MemberData(nameof(Cases))]
    public void Обовязкова_колонка_з_текстом_із_пробілів_не_заповнена(int tableId, string columnCode, int period, string blank)
    {
        var table = new TableDef(1, EcrCode.Create("T" + tableId.ToString(System.Globalization.CultureInfo.InvariantCulture)), new LocalizedText(), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, tableId);
        var required = new ColumnDef(tableId, EcrCode.Create(columnCode), new LocalizedText(), 1, CellDataType.String);
        SetId(required, tableId * 10);
        var rows = new Dictionary<string, long>(StringComparer.Ordinal) { ["R1"] = 101, ["R2"] = 102 };
        var cells = new List<CellRecord>
        {
            new(new CellAddress(new PeriodKey(period), 101, required.Id), tableId, new CellValueData { ValueString = "filled" }),
            new(new CellAddress(new PeriodKey(period), 102, required.Id), tableId, new CellValueData { ValueString = blank }),
        };

        var messages = TableValidation.MissingRequiredColumnMessages(table, [required], cells, rows);

        var message = Assert.Single(messages);
        Assert.Equal("R2", message.RowKey);
        Assert.Equal(columnCode, message.ColumnCode);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [MemberData(nameof(Cases))]
    public void PATCH_з_текстом_із_пробілів_стирає_комірку(int tableId, string columnCode, int period, string blank)
    {
        _ = period;
        var column = new ColumnDef(tableId, EcrCode.Create(columnCode), new LocalizedText(), 1, CellDataType.String);

        Assert.Null(CellValueReader.Read(FromWire(blank), column));
        Assert.Equal("x", CellValueReader.Read(FromWire("x"), column)?.ValueString);
    }

    /// <summary>
    /// Запис у сховище (<c>NormalizedCellStore</c>, <c>BulkCellLoader</c>) нормалізує той самий випадок: текст із пробілів
    /// лягає явною порожнечею, тож розбіжність «сервер — заповнено, сітка — порожньо» не відтвориться новим записом.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [MemberData(nameof(Cases))]
    public void Запис_нормалізує_текст_із_пробілів_у_порожнечу(int tableId, string columnCode, int period, string blank)
    {
        _ = (tableId, columnCode, period);
        var stored = new CellValueData { ValueString = blank, IsCalculated = true }.Normalized();

        Assert.True(stored.IsEmpty);
        Assert.Null(stored.ValueString);
        Assert.True(stored.IsCalculated);
        Assert.True(new CellValueData { ValueString = blank }.IsEmptyOrBlank());

        var filled = new CellValueData { ValueString = " x " };
        Assert.Same(filled, filled.Normalized());
        Assert.False(filled.IsEmptyOrBlank());
    }

    /// <summary>Значення так, як воно приходить через API: після JSON.</summary>
    private static object? FromWire(string value)
    {
        var request = new PatchCellsRequest(1, 202601, "UserEdit", [new PatchRow("R1", "0x01", [new PatchCell("C1", value)])]);
        var json = JsonSerializer.Serialize(request, Web);

        return JsonSerializer.Deserialize<PatchCellsRequest>(json, Web)!.Rows[0].Cells[0].Value;
    }

    private static void SetId<T>(T entity, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);
}
