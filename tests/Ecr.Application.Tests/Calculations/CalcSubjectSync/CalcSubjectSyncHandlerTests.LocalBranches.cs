using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture (DESIGN §2): гілки власного запиту над ОДНІЄЮ таблицею — одне читання таблиці на місяць, гілки
/// рахуються локально; читання таблиці спільне для потоків джерела. До правки кожна гілка — окреме читання джерела (live 17.12:
/// потік 19 — 4, потік 20 — 12 читань FlareDailyReport_V на місяць проти 1 у старої системи).
/// </summary>
public sealed partial class CalcSubjectSyncHandlerTests
{
    private const string TwoBranchesOneView =
        "SELECT EventId, StartTime, Modified, Value AS Total, N'a' AS Prop FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Value > 1"
        + " UNION ALL SELECT EventId, StartTime, Modified, Value AS Total, N'b' AS Prop FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Value <= 1";

    private static (CalcSubjectSyncHandler Handler, FakeView Source, List<Ecr.Application.Ports.CalcSubjectSyncWrite> Writes) LocalSetup()
    {
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = TwoBranchesOneView });
        source.TableEnabled = true;
        source.Rows = [Row("A", Utc(2026, 3, 5, 0), Utc(2026, 3, 6, 0), 2m), Row("B", Utc(2026, 3, 7, 0), Utc(2026, 3, 8, 0), 1m)];
        return (handler, source, Capture(store));
    }

    /// <summary>Одне читання таблиці на місяць; рядок потрапляє лише в гілку, чию умову виконує, з її літералом.</summary>
    /// <remarks>Мутація: <see cref="SyncQueryBounds.CompileLocal"/> → <c>null</c> — 24 читання (по гілці), червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public async Task Гілки_однієї_вʼюхи_читаються_одним_запитом_на_місяць()
    {
        var (handler, source, writes) = LocalSetup();

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(12, source.FullCalls.Count);
        Assert.All(source.FullCalls, c => Assert.StartsWith(FakeView.TablePrefix, c.Fallback, StringComparison.Ordinal));
        var upserts = writes.SelectMany(w => w.Upserts).ToDictionary(u => u.RowKey);
        Assert.Equal(["A", "B"], upserts.Keys.Order());
        Assert.Contains("\"Prop\":\"a\"", upserts["A"].ValuesJson, StringComparison.Ordinal);
        Assert.Contains("\"Prop\":\"b\"", upserts["B"].ValuesJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// Кожна вʼюха має одну гілку — читаються гілки з їхніми умовами (AF відсікає події за умовою: live 18.12, потік 17, тиждень —
    /// 4 гілки з умовами 83 с проти 169 с читання тих самих вʼюх лише за межами).
    /// </summary>
    /// <remarks>Мутація: правило «вʼюха спільна для ≥ 2 гілок» прибрано — читання таблиць, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public async Task Гілки_різних_вʼюх_читаються_з_умовами()
    {
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = TwoBranchesOneView.Replace(
            " UNION ALL SELECT EventId, StartTime, Modified, Value AS Total, N'b' AS Prop FROM [Master].[Category].[V]",
            " UNION ALL SELECT EventId, StartTime, Modified, Value AS Total, N'b' AS Prop FROM [Master].[Category].[W]",
            StringComparison.Ordinal) });
        source.TableEnabled = true;
        source.Rows = [Row("A", Utc(2026, 3, 5, 0), Utc(2026, 3, 6, 0), 2m)];
        _ = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(24, source.FullCalls.Count);
        Assert.DoesNotContain(source.FullCalls, c => c.Fallback?.StartsWith(FakeView.TablePrefix, StringComparison.Ordinal) == true);
    }

    /// <summary>Другий потік джерела над тією самою вʼюхою одразу після першого — жодного читання джерела.</summary>
    /// <remarks>
    /// ✎ огляд L MED-1: спільне — лише читання закритих місяців з тим самим відбитком проби; відкритий грудень (без проби) B читає
    /// сам. Мутація: спільне читання вимкнено — ще 11 читань, червоне.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public async Task Читання_вʼюхи_спільне_для_потоків_джерела()
    {
        var (handler, source, _) = LocalSetup();
        source.ProbeEnabled = true;
        await handler.SyncAsync(SubjectId, null, default);
        var before = source.FullCalls.Count;
        var probes = source.ProbeCalls.Count;

        await handler.SyncAsync(SubjectId + 1, null, default);

        Assert.Equal([Utc(2026, 12, 1, 0)], MonthsRead(source, before));
        Assert.Equal(1, source.FullCalls.Count - before);
        Assert.Equal(probes, source.ProbeCalls.Count);
    }
}
