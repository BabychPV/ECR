// tests/Ecr.Application.Tests/Calculations/CalcSubjectInputStampTests.cs
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ✎ fx-calc-subject-recalc-triggers: штамп входів періоду (<see cref="CalcSubjectInputStamp"/>) і ребра зі скрипта
/// (<see cref="CalcSubjectInputEdges"/>). ⛔ Доказ (локально): у <c>Compute</c> не пропускати записи поза місяцем чи не обрізати
/// вікно — червоніє <see cref="Нова_версія_з_червня_не_змінює_штампів_до_червня"/>; не фільтрувати значення джерела за місяцем —
/// червоніє <see cref="Значення_джерела_іншого_місяця_штампа_не_змінює"/>.
/// </summary>
public sealed class CalcSubjectInputStampTests
{
    private const int May = 209705;
    private const int June = 209706;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-3")]
    public void Нова_версія_з_червня_не_змінює_штампів_до_червня()
    {
        var before = new[] { Entry(1, null, null) };
        var after = new[] { Entry(1, null, new DateOnly(2097, 6, 1)), Entry(2, new DateOnly(2097, 6, 1), null) };

        Assert.Equal(Stamp(May, before), Stamp(May, after));
        Assert.NotEqual(Stamp(June, before), Stamp(June, after));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-3")]
    public void Правка_значення_запису_змінює_лише_місяці_його_вікна()
    {
        var before = new[] { Entry(2, new DateOnly(2097, 6, 1), null) };
        var edited = new[] { Entry(2, new DateOnly(2097, 6, 1), null) with { ValueTicks = 99 } };

        Assert.Equal(Stamp(May, before), Stamp(May, edited));
        Assert.NotEqual(Stamp(June, before), Stamp(June, edited));
    }

    /// <remarks>
    /// ✎ огляд #1111 LOW-1: контракт — у штамп іде лише місяць ПЕРІОДУ (DOCVALUE читає місяць рядка, тобто місяць прогону).
    /// Якщо колись з'явиться DOCVALUE з місяцем-зсувом (попередній місяць тощо), цей тест — місце, що мусить змінитись: штамп
    /// тоді має включати й прочитаний місяць, інакше правка того місяця перерахунку не дасть.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public void Значення_джерела_іншого_місяця_штампа_не_змінює()
    {
        var before = Source(new SourceDocumentValue(5, "T", "R", 1m), new SourceDocumentValue(6, "T", "R", 1m));
        var after = Source(new SourceDocumentValue(5, "T", "R", 1m), new SourceDocumentValue(6, "T", "R", 2m));

        Assert.Equal(CalcSubjectInputStamp.Compute(May, [], [], [before]), CalcSubjectInputStamp.Compute(May, [], [], [after]));
        Assert.NotEqual(CalcSubjectInputStamp.Compute(June, [], [], [before]), CalcSubjectInputStamp.Compute(June, [], [], [after]));

        // Документ з'явився (затвердили в стані «лише затверджене») — теж зміна.
        var none = new CalcSubjectSourceDocumentFact("SRC", 2097, null);
        Assert.NotEqual(CalcSubjectInputStamp.Compute(June, [], [], [none]), CalcSubjectInputStamp.Compute(June, [], [], [before]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Формат_s2_і_64_символи()
    {
        var stamp = Stamp(May, [Entry(1, null, null)]);
        Assert.Equal(64, stamp.Length);
        Assert.True(CalcSubjectInputStamp.IsCurrentFormat(stamp));
        Assert.False(CalcSubjectInputStamp.IsCurrentFormat(new string('e', 64)));
        Assert.False(CalcSubjectInputStamp.IsCurrentFormat(null));
    }

    /// <summary>
    /// AC-4/AC-5: майбутня методологія (вигаданий код TOX_*) отримує обидва ребра — довідник і документ-джерело — лише зі
    /// скрипта, без жодного літерала в коді тригерів.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-5")]
    public void Майбутня_методологія_отримує_обидва_ребра_зі_скрипта()
    {
        const string script = """
            rows from FLERT;
            var f = REGFIELD(REGFIND("TOX_FACTORS", "C1"), "FACTOR");
            var g = DOCVALUE("TOX_SRC", "T1", "R1");
            output Y: kg = row.Volume * f * g;
            """;

        var edges = CalcSubjectInputEdges.FromScript(script, NumericMode.Strict, isLibrary: false, isModuleLevel: false);

        Assert.Contains(new CalcSubjectInputEdge(CalcSubjectEdgeKind.Registry, "TOX_FACTORS"), edges);
        Assert.Contains(new CalcSubjectInputEdge(CalcSubjectEdgeKind.SourceDocument, "TOX_SRC"), edges);
        Assert.Equal(2, edges.Count);
    }

    /// <summary>
    /// ✎ calc-pi-2b (item 7): <c>STREAMVALUE</c> дає ребро <see cref="CalcSubjectEdgeKind.ReferenceStream"/>; у штамп місяця
    /// йдуть лише рядки потоку з часом до кінця місяця (as-of читання), а без потоків штамп той самий, що й до гілки.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "CALC-PI-AC-L")]
    public void Довідковий_потік_дає_ребро_і_входить_у_штамп_лише_до_кінця_місяця()
    {
        const string script = """
            rows from FLERT;
            var lim = STREAMVALUE("TOX_LIMIT_X", "Limit", period.End, "Train", row.Train);
            output Y: kg = row.Volume * lim;
            """;
        Assert.Equal(
            [new CalcSubjectInputEdge(CalcSubjectEdgeKind.ReferenceStream, "TOX_LIMIT_X")],
            CalcSubjectInputEdges.FromScript(script, NumericMode.Strict, isLibrary: false, isModuleLevel: false));

        var may = new CalcSubjectReferenceRowFact("TOX_LIMIT_X", "A", new DateTime(2097, 5, 31, 23, 0, 0), new DateTime(2097, 5, 31, 23, 0, 0), "h1", default);
        var june = may with { RowKey = "B", Time = new DateTime(2097, 6, 1), SourceTime = new DateTime(2097, 6, 1) };
        var none = CalcSubjectInputStamp.Compute(May, [], [], []);
        Assert.Equal(none, CalcSubjectInputStamp.Compute(May, [], [], [], []));
        Assert.NotEqual(none, CalcSubjectInputStamp.Compute(May, [], [], [], [may]));
        Assert.Equal(CalcSubjectInputStamp.Compute(May, [], [], [], [may]), CalcSubjectInputStamp.Compute(May, [], [], [], [may, june]));
        Assert.NotEqual(
            CalcSubjectInputStamp.Compute(May, [], [], [], [may]),
            CalcSubjectInputStamp.Compute(May, [], [], [], [may with { ValuesHash = "h2" }]));
    }

    /// <summary>✎ огляд #1111 №1: остання зміна — лише записів, чинних у місяці, і документів року періоду.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Остання_зміна_лише_входів_місяця()
    {
        var mayOnly = Entry(1, new DateOnly(2097, 5, 1), new DateOnly(2097, 6, 1)) with { };
        var entries = new[]
        {
            mayOnly with { LastChangedAt = new DateTime(2097, 1, 1) },
            Entry(2, new DateOnly(2097, 6, 1), null) with { LastChangedAt = new DateTime(2097, 9, 1) },
        };
        var sources = new[] { Source() with { LastChangedAt = new DateTime(2097, 3, 1) }, new CalcSubjectSourceDocumentFact("SRC", 2098, null) { LastChangedAt = new DateTime(2099, 1, 1) } };

        Assert.Equal(new DateTime(2097, 3, 1), CalcSubjectInputStamp.LastChange(May, entries, sources));
        Assert.Equal(new DateTime(2097, 9, 1), CalcSubjectInputStamp.LastChange(June, entries, sources));
        Assert.Null(CalcSubjectInputStamp.LastChange(209601, entries, []));
    }

    private static string Stamp(int period, IEnumerable<CalcSubjectRegistryEntryFact> entries)
        => CalcSubjectInputStamp.Compute(period, [10], entries, []);

    private static CalcSubjectRegistryEntryFact Entry(long id, DateOnly? from, DateOnly? to)
        => new(id, 10, "C" + id, true, false, null, from, to, 2, 1000 + id);

    private static CalcSubjectSourceDocumentFact Source(params SourceDocumentValue[] values)
        => new("SRC", 2097, new SourceDocumentData(values));
}
