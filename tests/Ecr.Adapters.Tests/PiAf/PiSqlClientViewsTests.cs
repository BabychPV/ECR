using System.Data;
using Ecr.Adapters.PiAf;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// PI-FLOW-C2 (<c>D-597</c>, AC-7/AC-9): дані з вʼюх <c>ECR_01_Air</c> трьох форм і запит за шаблоном — та сама форма
/// рядка; ім'я вʼюхи й шаблону не дає ін'єкції; відсутня вʼюха розпізнається. Відповіді RTQP — записані колонки вʼюх
/// з <c>ECR_01_Air_PISqlClientExportedObjects.sql</c> (<c>PermitMetaDataArea_V</c>, <c>Dictionary_Land_V</c>,
/// <c>EventFrameAttributes_V</c>) на <see cref="DataTableReader"/>.
/// </summary>
/// <remarks>
/// Мутаційні докази (2026-12-10, worktree <c>integ-pi-data-flow-c2</c>, кожна окремо, збірка зелена, після — відкат):
/// В1 — <c>QuoteName</c> без подвоєння <c>]</c> → червоніє <see cref="Імʼя_вʼюхи_в_дужках_без_інʼєкції"/>;
/// В2 — у <c>ReadEventViewRowsAsync</c> ім'я події з <c>Name</c> раніше за <c>EFName</c> → червоніє
/// <see cref="EF_wide_розгортається_в_довгу_форму_а_Name_лишається_атрибутом"/>;
/// В3 — <c>ReadsEventRows</c> завжди <c>false</c> → червоніє <see cref="Шаблон_подій_без_запиту_подій_читається_запитом_за_шаблоном"/>;
/// В4 — <c>IsObjectMissing</c> без перевірки <c>42S02</c> → червоніє <see cref="Відсутня_вʼюха_розпізнається"/>;
/// В5 — <c>ReadEntityRowsAsync</c> для шаблону без перевірки <c>ElementListQuery</c> → червоніє
/// <see cref="Налаштований_перелік_елементів_лишає_шаблон_на_старому_шляху"/>.
/// </remarks>
public sealed class PiSqlClientViewsTests
{
    private const string Requirement = "ФВ-13.13";

    private static readonly DateTime Start = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Element_wide_вʼюха_рядок_елемент_колонки_атрибути()
    {
        // PermitMetaDataArea_V: SELECT e.ID, e.Modified, e.Name, e.Description, e.Comment, v.* (ElementID, Name_En, Name_Ru).
        using var table = Table("ID", "Modified", "Name", "Description", "Comment", "ElementID", "Name_En", "Name_Ru");
        table.Rows.Add("guid-1", Start, "0001", "d", null, "guid-1", "Area A", "Участок А");
        table.Rows.Add(null, Start, "0002", null, null, null, "Area B", "Участок Б");

        using var reader = table.CreateDataReader();
        var rows = await PiSqlClientDataSource.ReadEntityRowsAsync(reader, 100, null, null, CancellationToken.None);

        Assert.False(rows.IsComplete); // другий рядок без ID — про зникнення не судять
        var first = rows.Rows[0];
        Assert.Equal(("guid-1", "0001"), (first.Id, first.Name));
        Assert.Equal(["Name_En", "Name_Ru"], first.Values.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("Area A", first.Values["Name_En"]);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Запит_за_шаблоном_дає_ту_саму_форму_рядка_що_вʼюха()
    {
        var (text, columns) = PiSqlClientDataSource.TemplateValuesText(
            PiSqlClientDataSource.DefaultTemplateElementValuesQuery, "AIR", "PermitMetaDataArea", ["Name_En", "Name_Ru"], units: false);
        Assert.Contains("N'PermitMetaDataArea'", text, StringComparison.Ordinal);
        Assert.Contains("{ N'Name_En', NULL, N'V0', NULL, NULL, NULL }", text, StringComparison.Ordinal);
        Assert.DoesNotContain("{columns}", text, StringComparison.Ordinal);

        using var table = Table("ElementId", "ElementName", "V0", "V1");
        table.Rows.Add("guid-1", "0001", "Area A", "Участок А");
        using var reader = table.CreateDataReader();
        var fromTemplate = await PiSqlClientDataSource.ReadEntityRowsAsync(reader, 100, null, columns, CancellationToken.None);

        using var view = Table("ID", "Name", "ElementID", "Name_En", "Name_Ru");
        view.Rows.Add("guid-1", "0001", "guid-1", "Area A", "Участок А");
        using var viewReader = view.CreateDataReader();
        var fromView = await PiSqlClientDataSource.ReadEntityRowsAsync(viewReader, 100, ["Name_En", "Name_Ru"], null, CancellationToken.None);

        Assert.True(fromTemplate.IsComplete);
        Assert.Equal(Describe(fromView.Rows[0]), Describe(fromTemplate.Rows[0]));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task EF_wide_розгортається_в_довгу_форму_а_Name_лишається_атрибутом()
    {
        // Dictionary_Land_V: ef.ID, ef.Modified, ef.StartTime, ef.EndTime, ef.Name AS EFName, a.* (EventFrameID, Time, Name, Value_En).
        using var table = Table("ID", "Modified", "StartTime", "EndTime", "EFName", "EventFrameID", "Time", "Name", "Value_En");
        table.Rows.Add("ef-1", Start, Start, Start.AddDays(1), "Frame 1", "ef-1", Start, "Gas", "12.5");

        using var reader = table.CreateDataReader();
        var read = await PiSqlClientDataSource.ReadEventViewRowsAsync(
            reader, "AIR", "Dictionary_Land_V", 10, null, null, CancellationToken.None);

        var ev = Assert.Single(read.Events);
        Assert.Equal(("ef-1", "Frame 1", "Dictionary_Land_V"), (ev.EventId, ev.Name, ev.TemplateName));
        Assert.Equal(["Name", "Value_En"], ev.Attributes.Select(a => a.Name));
        Assert.Equal("Gas", ev.Attributes[0].ValueString);
        Assert.Equal(12.5m, ev.Attributes[1].ValueNumeric);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task EF_long_рядок_атрибут_як_запит_подій()
    {
        // EventFrameAttributes_V: EFID, Template, Modified, StartTime, EndTime, Name, ATID, ParameterName, ParameterValue, Category.
        using var table = Table("EFID", "Template", "Modified", "StartTime", "EndTime", "Name", "ATID", "ParameterName", "ParameterValue", "Category");
        table.Rows.Add("ef-1", "HSE_Land_07", Start, Start, null, "F1", "a1", "Volume", "3", "c");
        table.Rows.Add("ef-1", "HSE_Land_07", Start, Start, null, "F1", "a2", "Unit", "m3", "c");

        using var reader = table.CreateDataReader();
        var read = await PiSqlClientDataSource.ReadEventViewRowsAsync(
            reader, "AIR", "HSE_Land_07_V", 10, null, null, CancellationToken.None);

        var ev = Assert.Single(read.Events);
        Assert.Equal(("HSE_Land_07", "F1"), (ev.TemplateName, ev.Name));
        Assert.Equal([("Volume", 3m, (string?)null), ("Unit", null, "m3")], ev.Attributes.Select(a => (a.Name, a.ValueNumeric, a.ValueString)));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Запит_за_шаблоном_подій_несе_одиниці()
    {
        var (_, columns) = PiSqlClientDataSource.TemplateValuesText(
            PiSqlClientDataSource.DefaultTemplateEventValuesQuery, "AIR", "HSE_401_Air", ["Flow"], units: true);
        using var table = Table("EventId", "EventName", "StartTime", "EndTime", "Modified", "EventFrameID", "V0", "U0");
        table.Rows.Add("ef-9", "F9", Start, null, null, "ef-9", 4.25d, "m3/h");

        using var reader = table.CreateDataReader();
        var read = await PiSqlClientDataSource.ReadEventViewRowsAsync(
            reader, "AIR", "HSE_401_Air", 10, null, columns, CancellationToken.None);

        var attribute = Assert.Single(Assert.Single(read.Events).Attributes);
        Assert.Equal(("Flow", 4.25m, "m3/h"), (attribute.Name, attribute.ValueNumeric, attribute.SourceUnitSymbol));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Імʼя_вʼюхи_в_дужках_без_інʼєкції()
    {
        Assert.Equal("SELECT * FROM [Master].[Category].[Constant_El_V]",
            PiSqlClientDataSource.ViewText(PiSqlClientDataSource.DefaultViewQuery, "Constant_El_V"));

        // Спроба вийти з дужок: `]` подвоюється, і все ім'я лишається одним ідентифікатором.
        Assert.Equal("[x]]; DROP VIEW y; --]", PiSqlClientDataSource.QuoteName("x]; DROP VIEW y; --"));
        Assert.Throws<BusinessRuleException>(() => PiSqlClientDataSource.QuoteName("bad\nname"));

        // Шаблон і атрибут — літерали з подвоєнням лапки.
        var (text, _) = PiSqlClientDataSource.TemplateValuesText("<N'{template}', {columns}>", "AIR", "T'1", ["A'b"], units: false);
        Assert.Equal("<N'T''1', { N'A''b', NULL, N'V0', NULL, NULL, NULL }>", text);
    }

    /// <summary>
    /// Огляд #1104 (LOW): підстановка — один прохід. Мутація: повернути два послідовні <c>Replace</c> (спершу
    /// <c>{template}</c>) → червоне: <c>{columns}</c> з імені шаблону розгортається.
    /// </summary>
    [Fact]
    [Trait("Requirement", Requirement)]
    public void Підставлене_ім_я_з_заповнювачем_не_розгортається_вдруге()
    {
        var (text, _) = PiSqlClientDataSource.TemplateValuesText("<N'{template}' | {columns}>", "AIR", "T{columns}", ["A{template}"], units: false);

        Assert.Equal("<N'T{columns}' | { N'A{template}', NULL, N'V0', NULL, NULL, NULL }>", text);
    }

    /// <summary>
    /// Огляд #1104 (картка): змапленої колонки немає у вʼюсі — рядок відмови й неповний знімок, а не мовчазний пропуск.
    /// Мутація: <c>complete</c> = <c>true</c> без перевірки відсутніх колонок → червоне.
    /// </summary>
    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Відсутня_змаплена_колонка_вʼюхи_дає_відмову_і_неповний_знімок()
    {
        using var view = Table("ID", "Name", "Name_En");
        view.Rows.Add("guid-1", "0001", "Area A");
        using var reader = view.CreateDataReader();

        var rows = await PiSqlClientDataSource.ReadEntityRowsAsync(reader, 100, ["Name_En", "Capacity"], null, CancellationToken.None);

        Assert.False(rows.IsComplete);
        var rejection = Assert.Single(rows.Rejections!);
        Assert.Contains("path=Capacity", rejection, StringComparison.Ordinal);
        Assert.Contains("err.ECR-INT-0404.sourcePathNotFound", rejection, StringComparison.Ordinal);
        Assert.Equal("Area A", Assert.Single(rows.Rows).Values["Name_En"]);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Запит_за_шаблоном_без_атрибутів_відмова()
    {
        var error = Assert.Throws<BusinessRuleException>(() => PiSqlClientDataSource.TemplateValuesText(
            PiSqlClientDataSource.DefaultTemplateElementValuesQuery, "AIR", "PermitConstant", [], units: false));

        Assert.Equal(PiSqlClientDataSource.TemplateAttributesRequiredKey, error.Details!["messageKey"]);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Відсутня_вʼюха_розпізнається()
    {
        Assert.True(PiSqlClientDataSource.IsObjectMissing(["42S02"], "whatever", "Permit_V"));
        Assert.True(PiSqlClientDataSource.IsObjectMissing(["HY000"], "Table [Permit_V] not found.", "Permit_V"));
        Assert.False(PiSqlClientDataSource.IsObjectMissing(["08S01"], "Communication link failure", "Permit_V"));
        Assert.False(PiSqlClientDataSource.IsObjectMissing(["HY000"], "Attribute Flow not found", "Permit_V"));

        var refusal = PiSqlClientDataSource.ViewMissing("AIR", "Permit_V");
        Assert.Equal((IExternalDataSource.ViewMissingKey, "Permit_V"), (refusal.Details!["messageKey"], refusal.Details["view"]));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Налаштований_перелік_елементів_лишає_шаблон_на_старому_шляху()
    {
        var legacy = Adapter(("PiSqlClient:AIR:ElementListQuery", "SELECT ?"));
        Assert.Null(await legacy.ReadEntityRowsAsync(Rows(SourceEntityKind.ElementTemplate, ["Name_En"]), CancellationToken.None));

        // Елемент — завжди старий шлях; вʼюха і шаблон без переліку — до з'єднання (рядок з'єднання не розбирається).
        var fresh = Adapter();
        Assert.Null(await fresh.ReadEntityRowsAsync(Rows(SourceEntityKind.Element, ["Name_En"]), CancellationToken.None));
        await Assert.ThrowsAsync<SourceNotConfiguredException>(
            () => fresh.ReadEntityRowsAsync(Rows(SourceEntityKind.TemplateView, []), CancellationToken.None));
        await Assert.ThrowsAsync<SourceNotConfiguredException>(
            () => fresh.ReadEntityRowsAsync(Rows(SourceEntityKind.ElementTemplate, ["Name_En"]), CancellationToken.None));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Шаблон_подій_без_запиту_подій_читається_запитом_за_шаблоном()
    {
        var adapter = Adapter();
        var query = new SourceEventQuery(1, 7, "HSE_401_Air", Start, Start.AddDays(1), [new("Flow", SourceEventAttributeScope.Event)]);

        // Без виду — як до C2: відмова «запит подій не налаштовано» до з'єднання.
        var legacy = await Assert.ThrowsAsync<BusinessRuleException>(() => adapter.ReadEventsAsync(query, CancellationToken.None));
        Assert.Equal("err.ECR-INT-0422.eventQueryNotConfigured", legacy.Details!["messageKey"]);

        // Шаблон подій і вʼюха — запит будує адаптер, далі з'єднання.
        await Assert.ThrowsAsync<SourceNotConfiguredException>(
            () => adapter.ReadEventsAsync(query with { EntityKind = SourceEntityKind.EventTemplate }, CancellationToken.None));
        await Assert.ThrowsAsync<SourceNotConfiguredException>(
            () => adapter.ReadEventsAsync(query with { EntityKind = SourceEntityKind.TemplateView, Template = "HSE_401_Air_V" }, CancellationToken.None));
    }

    private static SourceRowsQuery Rows(SourceEntityKind kind, IReadOnlyList<string> attributes)
        => new(1, kind, "PermitMetaDataArea", attributes);

    private static PiSqlClientDataSource Adapter(params (string Key, string? Value)[] settings)
    {
        var store = Substitute.For<ICollectionStore>();
        store.FindDataSourceAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(PiSqlClientSourceKeyTests.Rtqp("AIR"));
        return new PiSqlClientDataSource(store, Substitute.For<ISecretProvider>(), PiSqlClientSourceKeyTests.Settings(settings));
    }

    private static string Describe(SourceRow row)
        => $"{row.Id}|{row.Name}|" + string.Join(";", row.Values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value}"));

    private static DataTable Table(params string[] columns)
    {
        var table = new DataTable();
        foreach (var column in columns)
        {
            table.Columns.Add(column, typeof(object));
        }

        return table;
    }
}
