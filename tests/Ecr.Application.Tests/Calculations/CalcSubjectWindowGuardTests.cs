// tests/Ecr.Application.Tests/Calculations/CalcSubjectWindowGuardTests.cs
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ✎ project-window (рішення власника 14.12 «закрите вікно блокує все однаково»): хто блокує місяць
/// (<see cref="StreamFreeze.ClosedOwner"/>) і що означає «рік із закритими місяцями»
/// (<see cref="CalcSubjectWindowGuard.ClosedMonthsOfYear"/>).
/// </summary>
/// <remarks>
/// Мутації (локально): у <see cref="StreamFreeze.ClosedOwner"/> не дивитись на <c>Enforced</c> — червоне «старі правила»;
/// <c>&gt;=</c> → <c>&gt;</c> у <see cref="StreamFreeze.WindowElapsed"/> — червоне «рівно в момент кінця» (і тут, і в
/// <c>StreamFreezeTests</c>: визначення одне).
/// </remarks>
public sealed class CalcSubjectWindowGuardTests
{
    private static readonly DateTime End2026 = new(2027, 2, 14, 19, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime End2027 = new(2028, 2, 14, 19, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Місяць_блокує_лише_власник_під_новими_правилами_рівно_з_моменту_кінця_вікна()
    {
        var y2026 = Link(26, 2026, End2026) with { Enforced = true };
        var y2027 = Link(27, 2027, End2027) with { Enforced = true };
        IReadOnlyList<CalcSubjectProjectLink> links = [y2026, y2027];

        Assert.Null(StreamFreeze.ClosedOwner(202606, links, End2026.AddTicks(-1)));
        Assert.Same(y2026, StreamFreeze.ClosedOwner(202606, links, End2026));

        // Місяць сусіднього проєкту, чиє вікно ще відкрите, і місяць без власника — не заблоковані.
        Assert.Null(StreamFreeze.ClosedOwner(202701, links, End2026));
        Assert.Null(StreamFreeze.ClosedOwner(202501, links, End2027.AddYears(1)));
        Assert.Null(StreamFreeze.ClosedOwner(202613, links, End2027.AddYears(1)));

        // Те саме джерело правди, що в синхронізації: множина WindowClosed каже те саме про кожен місяць.
        var freeze = StreamFreeze.Of(links, End2026);
        foreach (var key in Enumerable.Range(202601, 12).Concat(Enumerable.Range(202701, 12)))
        {
            Assert.Equal(freeze.WindowClosed.Contains(key), StreamFreeze.ClosedOwner(key, links, End2026) is not null);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Старі_правила_і_місяць_без_єдиного_власника_не_блокують()
    {
        // Старі правила: кінець вікна навіть заданий і давно минув — не блокує.
        var old = Link(26, 2026, End2026);
        Assert.Null(StreamFreeze.ClosedOwner(202606, [old], End2026.AddYears(5)));
        Assert.Empty(CalcSubjectWindowGuard.ClosedMonthsOfYear([old], 2026, End2026.AddYears(5)));

        // Два проєкти на той самий місяць (старі дані з перетином): власника немає — правило не застосовується.
        var a = Link(1, 2026, End2026) with { Enforced = true };
        var b = Link(2, 2026, End2026) with { Enforced = true };
        Assert.Null(StreamFreeze.ClosedOwner(202606, [a, b], End2026.AddYears(1)));

        // Жодної прив'язки.
        Assert.Null(StreamFreeze.ClosedOwner(202606, [], End2026.AddYears(1)));
        Assert.Empty(CalcSubjectWindowGuard.ClosedMonthsOfYear([], 2026, End2026.AddYears(1)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Архівування_проєкту_із_закритим_вікном_не_знімає_заборони()
    {
        var archived = Link(26, 2026, End2026) with { Enforced = true, Archived = true };

        // Синхронізація такий місяць відносить до «архів», а не «вікно закрите» — але запуск він блокує так само.
        Assert.Empty(StreamFreeze.Of([archived], End2026).WindowClosed);
        Assert.Same(archived, StreamFreeze.ClosedOwner(202606, [archived], End2026));

        // Архівний проєкт, чиє вікно ще відкрите, цим правилом не блокується (як доти).
        Assert.Null(StreamFreeze.ClosedOwner(202606, [archived], End2026.AddTicks(-1)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Рік_закритий_якщо_хоч_один_його_місяць_має_власника_поза_вікном()
    {
        // Проєкт липень 2025 — червень 2026 (вікно закрите) і проєкт липень — грудень 2026 (вікно відкрите).
        var first = new CalcSubjectProjectLink(1, "P1", new DateOnly(2025, 7, 1), new DateOnly(2026, 6, 30), "UTC", 45, 0, 0, [])
        {
            Enforced = true,
            WindowEndsAtUtc = End2026.AddMonths(-6),
        };
        var second = new CalcSubjectProjectLink(2, "P2", new DateOnly(2026, 7, 1), new DateOnly(2026, 12, 31), "UTC", 45, 0, 0, [])
        {
            Enforced = true,
            WindowEndsAtUtc = End2026,
        };
        var now = End2026.AddMonths(-1);

        var closed = CalcSubjectWindowGuard.ClosedMonthsOfYear([first, second], 2026, now);
        Assert.Equal(Enumerable.Range(202601, 6), closed.Select(c => c.PeriodKey));
        Assert.All(closed, c => Assert.Same(first, c.Owner));
        Assert.Equal(Enumerable.Range(202507, 6), CalcSubjectWindowGuard.ClosedMonthsOfYear([first, second], 2025, now).Select(c => c.PeriodKey));
        Assert.Empty(CalcSubjectWindowGuard.ClosedMonthsOfYear([first, second], 2027, now));

        var subject = Subject();
        var refusal = CalcSubjectWindowGuard.SourceYearRefused(subject, 2026, closed);
        Assert.Equal(ErrorCodes.MethodologyConflict, refusal.ErrorCode);
        Assert.Equal(CalcSubjectWindowGuard.SourceYearKey, refusal.Details!["messageKey"]);
        Assert.Equal(("TEST_STREAM", "2026", "P1", "6", "202601, 202602, 202603, 202604, 202605, 202606"), (
            refusal.Details["code"], refusal.Details["year"], refusal.Details["projectCode"], refusal.Details["count"], refusal.Details["periods"]));
        Assert.False(CalcSubjectWindowGuard.IsRunRefusal(refusal));

        // Усі власники закритих місяців в архіві — ключ «власник в архіві»; хоч один не в архіві — старий ключ.
        var allArchived = CalcSubjectWindowGuard.SourceYearRefused(subject, 2026, [.. closed.Select(c => (c.PeriodKey, c.Owner with { Archived = true }))]);
        Assert.Equal(CalcSubjectWindowGuard.SourceYearArchivedKey, allArchived.Details!["messageKey"]);
        Assert.Equal(("P1", "6"), (allArchived.Details["projectCode"], allArchived.Details["count"]));
        var mixed = CalcSubjectWindowGuard.SourceYearRefused(subject, 2026, [(closed[0].PeriodKey, closed[0].Owner with { Archived = true }), closed[1]]);
        Assert.Equal(CalcSubjectWindowGuard.SourceYearKey, mixed.Details!["messageKey"]);

        // Вікно першого проєкту продовжено — рік знову відкритий.
        Assert.Empty(CalcSubjectWindowGuard.ClosedMonthsOfYear([first with { WindowEndsAtUtc = End2026 }, second], 2026, now));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Відмову_запуску_впізнає_лише_її_ключ()
    {
        var owner = Link(26, 2026, End2026) with { Enforced = true };
        var refusal = CalcSubjectWindowGuard.RunRefused(Subject(), 202606, owner);

        Assert.Equal(ErrorCodes.MethodologyConflict, refusal.ErrorCode);
        Assert.Equal((CalcSubjectWindowGuard.RunKey, "TEST_STREAM", "202606", "P26"), (
            refusal.Details!["messageKey"], refusal.Details["code"], refusal.Details["periodKey"], refusal.Details["projectCode"]));
        Assert.True(CalcSubjectWindowGuard.IsRunRefusal(refusal));

        // Архівний власник: окремий ключ, ті самі деталі; автоматичний запуск пропускає й таку відмову.
        var archived = CalcSubjectWindowGuard.RunRefused(Subject(), 202606, owner with { Archived = true });
        Assert.Equal((CalcSubjectWindowGuard.RunArchivedKey, "TEST_STREAM", "202606", "P26"), (
            archived.Details!["messageKey"], archived.Details["code"], archived.Details["periodKey"], archived.Details["projectCode"]));
        Assert.True(CalcSubjectWindowGuard.IsRunRefusal(archived));
        Assert.True(CalcSubjectWindowGuard.IsRunArchivedRefusal(archived));
        Assert.False(CalcSubjectWindowGuard.IsRunArchivedRefusal(refusal));

        // Інші відмови запуску (погоджено, без ключа, не наш тип) — збій, а не пропуск.
        Assert.False(CalcSubjectWindowGuard.IsRunRefusal(RunCalcSubjectHandler.Approved(Subject(), 202606)));
        Assert.False(CalcSubjectWindowGuard.IsRunRefusal(new BusinessRuleException(ErrorCodes.MethodologyConflict, "x")));
        Assert.False(CalcSubjectWindowGuard.IsRunRefusal(new InvalidOperationException("x")));
        Assert.False(CalcSubjectWindowGuard.IsRunRefusal(null));
    }

    private static CalcSubjectProjectLink Link(int id, int year, DateTime windowEndsAtUtc)
        => new(id, "P" + id, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), "Asia/Atyrau", 45, 0, 0, []) { WindowEndsAtUtc = windowEndsAtUtc };

    private static CalcSubjectInfo Subject()
        => new(
            7, "TEST_STREAM", "Test stream", 1, "TEST_SOURCE", ExternalTransport.Sql, string.Empty, ["EFID"], null, 3, "TEST_METHOD",
            CalcSubjectGrain.Event, null, true);
}
