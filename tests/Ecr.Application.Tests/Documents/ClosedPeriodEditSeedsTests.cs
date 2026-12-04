// tests/Ecr.Application.Tests/Documents/ClosedPeriodEditSeedsTests.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ P-1201-LIMITS: насіння правки в закритому періоді, який обійшов адміністратор, несе позначку періоду; решта насіння — те саме.
/// </summary>
public sealed class ClosedPeriodEditSeedsTests
{
    // ✎ P-1204-ISSUES-ONE-SOURCE (огляд HIGH-1): кожен період правки людини — позначка humanEdit (і без обходу).
    // Мутація (локально): не додавати HumanEditMarker — червоний.
    private static readonly string[] SeedOnly =
        ["""{"rowId":5,"columnDefId":7,"periodKey":202601,"tableInstanceId":9}""", """{"periodKey":202601,"tableInstanceId":9,"humanEdit":true}"""];
    private static readonly string[] SeedAndMarker =
        [.. SeedOnly, """{"periodKey":202601,"adminClosed":true}"""];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public void Позначка_лише_для_обійденого_періоду(bool bypassed)
    {
        var uow = Substitute.For<IUnitOfWork>();
        uow.BypassedClosedPeriod(bypassed ? 202601 : 202602).Returns(true);

        var json = JsonSerializer.SerializeToElement(
            new { Cells = ClosedPeriodEditSeeds.Cells([new RecalculationSeed(5, 7)], 202601, 9, uow) }, JsonSerializerOptions.Web);

        Assert.Equal(
            bypassed ? SeedAndMarker : SeedOnly,
            json.GetProperty("cells").EnumerateArray().Select(c => c.GetRawText()).ToArray());
    }

    /// <summary>Обхід закритого періоду переживає запис події (Quartz ставить задачу після коміту); інші обходи й читання — ні.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public void Журнал_пам_ятає_обійдений_закритий_період_після_коміту()
    {
        var journal = new AdminBypassJournal();
        journal.Note(new AdminBypassNote(AdminBypassKind.Deny, 1, 0, 202602));
        journal.Note(new AdminBypassNote(AdminBypassKind.ClosedPeriod, 1, 0, 202601));
        journal.Clear();

        Assert.True(journal.BypassedClosedPeriod(202601));
        Assert.False(journal.BypassedClosedPeriod(202602));

        journal.Disarm();
        Assert.False(journal.BypassedClosedPeriod(202601));
    }
}
