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

    /// <summary>
    /// fx-methodology-substance-registry-use: a stamp from before the implicit uses is still compared by its named inputs; when those
    /// are the same, the implicit part is judged by time (ImplicitUsesUnknown). Two stamps with implicit uses are compared by all values.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-methodology-substance-registry-use")]
    public void Stamp_without_implicit_uses_is_compared_by_its_named_inputs()
    {
        var own = Entry(1, null, null);
        var substance = Entry(2, null, null) with { RegistryDefId = 77 };
        string Wider(params CalcSubjectRegistryEntryFact[] facts) => CalcSubjectInputStamp.Compute(May, [own.RegistryDefId, 77], facts, [], null, [77]);
        var named = CalcSubjectInputStamp.Compute(May, [own.RegistryDefId], [own], []);
        var wider = Wider(own, substance);

        Assert.Equal(64, wider.Length);
        Assert.True(CalcSubjectInputStamp.IsCurrentFormat(wider));
        Assert.Equal(CalcSubjectStampVerdict.ImplicitUsesUnknown, CalcSubjectInputStamp.Compare(named, wider));
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(CalcSubjectInputStamp.WithChangedImplicitUses(wider), wider));
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(named, Wider(own with { ValueTicks = 99 }, substance)));
        Assert.Equal(CalcSubjectStampVerdict.Baseline, CalcSubjectInputStamp.Compare(wider, named));
        Assert.Equal(CalcSubjectStampVerdict.Same, CalcSubjectInputStamp.Compare(wider, wider));
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(wider, Wider(own, substance with { ValueTicks = 99 })));
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(wider, Wider(own with { ValueTicks = 99 }, substance)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Формат_s3_і_64_символи()
    {
        var stamp = Stamp(May, [Entry(1, null, null)]);
        Assert.Equal(64, stamp.Length);
        Assert.StartsWith("s3", stamp, StringComparison.Ordinal);
        Assert.True(CalcSubjectInputStamp.IsCurrentFormat(stamp));
        Assert.False(CalcSubjectInputStamp.IsCurrentFormat(new string('e', 64)));
        Assert.False(CalcSubjectInputStamp.IsCurrentFormat("s2" + new string('e', 62)));
        Assert.False(CalcSubjectInputStamp.IsCurrentFormat(null));
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (AC-1, AC-0): затвердження документа-джерела за травень БЕЗ зміни значень змінює штамп
    /// травня (і лише травня) і робить період застарілим. ⛔ RED до фіксу: штамп рахувався лише зі значень — однаковий.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    public void Затвердження_джерела_місяця_без_зміни_значень_робить_місяць_застарілим()
    {
        var values = new[] { new SourceDocumentValue(5, "T", "R", 1m), new SourceDocumentValue(6, "T", "R", 1m) };
        var draft = Source(values);
        var approvedMay = Approved(values, Part(5, 1, At(1)));

        var mayBefore = CalcSubjectInputStamp.Compute(May, [], [], [draft]);
        var mayAfter = CalcSubjectInputStamp.Compute(May, [], [], [approvedMay]);
        Assert.NotEqual(mayBefore, mayAfter);
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(mayBefore, mayAfter));
        Assert.Equal(CalcSubjectInputStamp.Compute(June, [], [], [draft]), CalcSubjectInputStamp.Compute(June, [], [], [approvedMay]));
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (AC-3): дубль події затвердження (той самий момент) — той самий штамп; лише повернення в
    /// роботу — нічого; повторне затвердження ПІСЛЯ повернення (новий момент) — застарілий один раз; правка значень — застарілий.
    /// ⛔ Доказ: у <c>Compare</c> будь-яка різниця частини затвердження — Stale — червоне на кроці «лише повернення»; без
    /// порівняння моменту — червоне на повторному затвердженні.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-3")]
    public void Повторне_затвердження_після_повернення_застаріле_один_раз_дубль_ні()
    {
        var values = new[] { new SourceDocumentValue(5, "T", "R", 1m) };
        var approved = CalcSubjectInputStamp.Compute(May, [], [], [Approved(values, Part(5, 1, At(1)))]);
        var duplicate = CalcSubjectInputStamp.Compute(May, [], [], [Approved(values, Part(5, 1, At(1)))]);
        var reopened = CalcSubjectInputStamp.Compute(May, [], [], [Source(values)]);
        var reapproved = CalcSubjectInputStamp.Compute(May, [], [], [Approved(values, Part(5, 1, At(2)))]);

        Assert.Equal(approved, duplicate);
        Assert.Equal(CalcSubjectStampVerdict.Same, CalcSubjectInputStamp.Compare(approved, reopened));
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(approved, reapproved));
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(reopened, reapproved));
        Assert.Equal(CalcSubjectStampVerdict.Same, CalcSubjectInputStamp.Compare(reapproved, reapproved));

        var editedWhileReopened = CalcSubjectInputStamp.Compute(May, [], [], [Source(new SourceDocumentValue(5, "T", "R", 2m))]);
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(approved, editedWhileReopened));
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (огляд координатора): затвердили частину шаблону B і повернули частину шаблону A того
    /// самого місяця — кількість затверджених та сама, але це нове затвердження: застарілий. ⛔ RED на версії з кількістю
    /// (628dde3c5): там вердикт «без змін».
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-0")]
    public void Затвердження_одного_шаблону_з_поверненням_іншого_не_гаситься()
    {
        var values = new[] { new SourceDocumentValue(5, "T", "R", 1m) };
        var before = CalcSubjectInputStamp.Compute(May, [], [], [
            Approved(values, Part(5, 1, At(1))) with { TemplateCode = "SRC_A" },
            Source(values) with { TemplateCode = "SRC_B" }]);
        var after = CalcSubjectInputStamp.Compute(May, [], [], [
            Source(values) with { TemplateCode = "SRC_A" },
            Approved(values, Part(5, 7, At(2))) with { TemplateCode = "SRC_B" }]);

        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(before, after));
    }

    /// <summary>
    /// ✎ огляд #1115 MED: друга частина, затверджена в ту саму СЕКУНДУ (інша мілісекунда) чи в ту саму мілісекунду, — застарілий;
    /// частина без моменту затвердження теж рахується. ⛔ RED на 3e38b0ed1 (секунди, без кількості): обидва «без змін».
    /// Мутації: у <c>Compare</c> прибрати «той самий момент і частин більше» — червоне; момент у секундах замість мс — червоне на
    /// повторному затвердженні тієї самої частини в ту саму секунду.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-0")]
    public void Друга_частина_в_ту_саму_секунду_чи_без_моменту_застаріла()
    {
        var values = new[] { new SourceDocumentValue(5, "T", "R", 1m) };
        var at = new DateTime(2097, 6, 1, 8, 0, 0, 100, DateTimeKind.Utc);
        var one = CalcSubjectInputStamp.Compute(May, [], [], [Approved(values, Part(5, 1, at))]);

        var sameSecond = CalcSubjectInputStamp.Compute(May, [], [], [Approved(values, Part(5, 1, at), Part(5, 2, at.AddMilliseconds(400)))]);
        var sameMillisecond = CalcSubjectInputStamp.Compute(May, [], [], [Approved(values, Part(5, 1, at), Part(5, 2, at))]);
        var withoutMoment = CalcSubjectInputStamp.Compute(May, [], [], [Approved(values, Part(5, 1, at), new SourceApprovedPart(5, 1, 3, null))]);

        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(one, sameSecond));
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(one, sameMillisecond));
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(one, withoutMoment));
        Assert.Equal(CalcSubjectStampVerdict.Same, CalcSubjectInputStamp.Compare(sameMillisecond, one));

        // Повернули й знову затвердили ту саму частину в ту саму секунду: кількість та сама, різниця — лише мілісекунди.
        var reapprovedSameSecond = CalcSubjectInputStamp.Compute(May, [], [], [Approved(values, Part(5, 1, at.AddMilliseconds(300)))]);
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(one, reapprovedSameSecond));

        var draft = CalcSubjectInputStamp.Compute(May, [], [], [Source(values)]);
        var onlyWithoutMoment = CalcSubjectInputStamp.Compute(May, [], [], [Approved(values, new SourceApprovedPart(5, 1, 3, null))]);
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(draft, onlyWithoutMoment));
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (огляд #1111 MED-1): штамп попереднього формату <c>s2</c> з тими самими значеннями —
    /// вихідна точка (викатка не ставить усіх у чергу), з іншими — застарілий; штамп без префікса — як і раніше, «невідомо».
    /// ⛔ Доказ: у <c>ValuesPart</c> не розпізнавати <c>s2</c> — червоне (Legacy замість Baseline/Stale).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    public void Штамп_s2_порівнюється_за_значеннями()
    {
        var current = CalcSubjectInputStamp.Compute(May, [], [], [Approved([new SourceDocumentValue(5, "T", "R", 1m)], Part(5, 1, At(1)), Part(5, 2, At(3)))]);
        var sameValues = "s2" + current[18..] + "9f00112233aabbcc";
        var otherValues = "s2" + new string('0', 62);

        Assert.Equal(CalcSubjectStampVerdict.Baseline, CalcSubjectInputStamp.Compare(sameValues, current));
        Assert.Equal(CalcSubjectStampVerdict.Stale, CalcSubjectInputStamp.Compare(otherValues, current));
        Assert.Equal(CalcSubjectStampVerdict.Legacy, CalcSubjectInputStamp.Compare(new string('e', 64), current));
        Assert.Equal(CalcSubjectStampVerdict.Legacy, CalcSubjectInputStamp.Compare(null, current));
        Assert.Equal(CalcSubjectStampVerdict.Same, CalcSubjectInputStamp.Compare(current, current));
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger: частина значень штампа s3 — ті самі символи, що в s2 (хеш тих самих входів), тож
    /// перехід формату нічого не перераховує. Еталон — SHA-256 входів, порахований тут незалежно.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Частина_значень_s3_збігається_з_хешем_s2()
    {
        var stamp = CalcSubjectInputStamp.Compute(May, [], [], [Source(new SourceDocumentValue(5, "T", "R", 1.50m))]);
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("dSRC:T|R|1.5;")))[..46];

        Assert.Equal(expected, stamp[18..]);
        Assert.StartsWith("s3" + new string('0', 16), stamp, StringComparison.Ordinal);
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

    private static CalcSubjectSourceDocumentFact Approved(SourceDocumentValue[] values, params SourceApprovedPart[] parts)
        => Source(values) with { ApprovedParts = parts };

    private static SourceApprovedPart Part(int month, int part, DateTime at) => new(month, 1, part, at);

    private static DateTime At(int minute) => new(2097, 6, 1, 8, minute, 0, DateTimeKind.Utc);
}
