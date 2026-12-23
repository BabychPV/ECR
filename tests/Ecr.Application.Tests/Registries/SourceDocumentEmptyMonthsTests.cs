// tests/Ecr.Application.Tests/Registries/SourceDocumentEmptyMonthsTests.cs
using Ecr.Application.Registries;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// land-gas-silent-zero: місяць потоку HSE400 «без складу» — введено хоч щось, і все введене нуль (doc 98, листопад 2026:
/// 175 комірок, усі 0). Окремий нульовий показник і порожній місяць — не він.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed class SourceDocumentEmptyMonthsTests
{
    [Fact]
    public void Усі_введені_нулі_місяць_без_складу()
    {
        var found = SourceDocumentEmptyMonths.Find(
        [
            Cell(11, "FG_Internal", "Methane", 0m),
            Cell(11, "FG_Internal", "H2S", 0m),
        ]);

        Assert.Equal(new SourceDocumentEmptyMonth(2026, 11, "FG_Internal"), Assert.Single(found));
    }

    [Fact]
    public void Частково_нульовий_місяць_зі_складом_не_порожній()
    {
        // LPG_HMB січень–жовтень: H2S і C12 введено 0, решта — ні.
        Assert.Empty(SourceDocumentEmptyMonths.Find(
        [
            Cell(10, "LPG_HMB", "H2S", 0m),
            Cell(10, "LPG_HMB", "C12_1", 0m),
            Cell(10, "LPG_HMB", "Propane", 73.56m),
        ]));
    }

    [Fact]
    public void Ненуль_на_останньому_місці_теж_рахується()
        => Assert.Empty(SourceDocumentEmptyMonths.Find(
        [
            Cell(10, "FG_HMB", "Methane", 0m),
            Cell(10, "FG_HMB", "nPMercaptan", 0.0000000370458m),
        ]));

    [Fact]
    public void Порожній_місяць_не_входить()
        => Assert.Empty(SourceDocumentEmptyMonths.Find([]));

    [Fact]
    public void Розрахункові_рядки_не_роблять_місяць_заповненим()
    {
        // Чистий азот: методологія HSE400 дала F_Nitrogen = 100 і F_Density20 = 1,1652 з нульового вводу.
        var found = SourceDocumentEmptyMonths.Find(
        [
            Cell(11, "FG_Makat", "Methane", 0m),
            Cell(11, "FG_Makat", "F_Nitrogen", 100m),
            Cell(11, "FG_Makat", "F_Density20", 1.1652m),
        ]);

        Assert.Equal("FG_Makat", Assert.Single(found).Stream);
    }

    [Fact]
    public void Лише_розрахункові_нулі_без_вводу_не_місяць_без_складу()
        => Assert.Empty(SourceDocumentEmptyMonths.Find([Cell(12, "FG_Makat", "F_Density20", 0m)]));

    [Fact]
    public void Потоки_місяці_й_роки_окремо_за_порядком()
    {
        var found = SourceDocumentEmptyMonths.Find(
        [
            Cell(11, "LPG_HMB", "Propane", 0m),
            Cell(11, "FG_HMB", "Methane", 0m),
            Cell(10, "FG_HMB", "Methane", 85m),
            Cell(9, "FG_HMB", "Methane", 0m),
            Cell(11, "FG_Export", "Methane", 85m),
            Cell(11, "FG_HMB", "Methane", 85m, year: 2025),
        ]);

        Assert.Equal(
            [
                new SourceDocumentEmptyMonth(2026, 9, "FG_HMB"),
                new SourceDocumentEmptyMonth(2026, 11, "FG_HMB"),
                new SourceDocumentEmptyMonth(2026, 11, "LPG_HMB"),
            ],
            found);
    }

    [Fact]
    public void Потік_без_регістру_і_місяць_поза_роком()
    {
        Assert.Empty(SourceDocumentEmptyMonths.Find([Cell(11, "FG_HMB", "Methane", 0m), Cell(11, "fg_hmb", "Ethane", 5m)]));
        Assert.Empty(SourceDocumentEmptyMonths.Find([Cell(0, "FG_HMB", "Methane", 0m), Cell(13, "FG_HMB", "Methane", 0m)]));
    }

    private static SourceDocumentCell Cell(int month, string stream, string row, decimal value, int year = 2026)
        => new(year, month, stream, row, value, IsCalculated: row.StartsWith("F_", StringComparison.Ordinal)); // фікстура: F_ = рядок «лише для читання»
}
