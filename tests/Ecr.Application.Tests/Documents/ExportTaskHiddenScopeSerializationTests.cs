// tests/Ecr.Application.Tests/Documents/ExportTaskHiddenScopeSerializationTests.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.TestKit;
using Xunit;
using NamedMonths = Ecr.Application.Security.NamedMonths;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// S6: межі читання (<c>HiddenTableDefIds</c>/<c>HiddenColumnDefIds</c>) їдуть у
/// завданні експорту через чергу — JSON із <c>JsonSerializerDefaults.Web</c>, як
/// у <c>QuartzJobScheduler</c> і <c>ExportPayload.Parse</c>.
/// </summary>
public sealed class ExportTaskHiddenScopeSerializationTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Межі_переживають_чергу()
    {
        var task = new ExcelExportTask(
            7, new ExcelExportOptions(false, false, "en", 202601, [3, 5], [11]), "x", DocumentExportFormat.Csv);

        var back = JsonSerializer.Deserialize<ExcelExportTask>(JsonSerializer.Serialize<object>(task, Web), Web)!;

        Assert.Equal([3, 5], back.Options.HiddenTableDefIds);
        Assert.Equal([11], back.Options.HiddenColumnDefIds);
    }

    /// <summary>
    /// ⚠ Завдання, поставлене ДО S6, не має ні меж, ні замовника: обидва
    /// читаються як <c>null</c> — «не передано», а НЕ «заборон немає».
    /// </summary>
    /// <remarks>
    /// ⛔ Раніше цей тест фіксував, що таке завдання експортується без фільтра.
    /// Тепер <c>ExcelExportJob</c> закрито за замовчуванням: межі без замовника
    /// не порахувати, тож задача провалюється (<c>ECR-AUTH-0401</c>); з
    /// замовником, але без меж — рахує їх від його імені. Наскрізно —
    /// <c>DenyReadTests.LegacyExportTask</c> (Api).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Завдання_до_S6_читається_без_меж_і_без_замовника()
    {
        const string legacy =
            """{"documentId":7,"options":{"includeFormulas":false,"includeStyles":false,"language":"en","periodKey":202601},"exportId":"x","format":"xlsx"}""";

        var back = JsonSerializer.Deserialize<ExcelExportTask>(legacy, Web)!;

        Assert.Null(back.Options.HiddenTableDefIds);
        Assert.Null(back.Options.HiddenColumnDefIds);
        Assert.Null(back.RequestedByUserId);
        Assert.Equal(202601, back.Options.PeriodKey);
    }

    /// <summary>
    /// The months a file may name next to a column added after their approval travel with the task; a task that doesn't say it names none.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    public void The_months_a_file_may_name_survive_the_queue()
    {
        IReadOnlyList<LateColumn> late = [new(TableInstanceId: 500, TableDefId: 3, ColumnDefId: 11, IsLeftOut: false, Months: [202601, 202602, 202603])];
        var named = new NamedMonths(false, new Dictionary<int, IReadOnlyList<int>> { [202601] = [], [202602] = [3] });
        var task = new ExcelExportTask(7, new ExcelExportOptions(false, false, "en", 202601, [], []) { NamedMonths = named }, "x");

        var back = JsonSerializer.Deserialize<ExcelExportTask>(JsonSerializer.Serialize<object>(task, Web), Web)!;

        Assert.Equal([202601], back.Options.NamedMonths!.Of(late)[(500, 11)]);
        Assert.Equal([202601, 202602, 202603], (NamedMonths.None with { All = true }).Of(late)[(500, 11)]);
        Assert.Empty(NamedMonths.None.Of(late));
    }

    /// <summary>S6: замовник переживає чергу — за ним задача кладе файл і, коли треба, рахує межі.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Замовник_переживає_чергу()
    {
        var task = new ExcelExportTask(
            7, new ExcelExportOptions(false, false, "en", 202601), "x", DocumentExportFormat.Json, RequestedByUserId: 42);

        var back = JsonSerializer.Deserialize<ExcelExportTask>(JsonSerializer.Serialize<object>(task, Web), Web)!;

        Assert.Equal(42, back.RequestedByUserId);
    }
}
