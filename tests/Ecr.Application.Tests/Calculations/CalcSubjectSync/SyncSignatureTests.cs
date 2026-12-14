using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-sync-own-query (план «вікно проєкту» §4 п. 5–6): підпис стану синку з відбитком конфігурації потоку і режим
/// читання запиту (ділимість, <c>@Modified</c>).
/// </summary>
/// <remarks>
/// Мутації (докази): частину конфігурації прибрано з відбитка — червоніє її рядок у
/// <see cref="Відбиток_змінюється_з_кожною_частиною_конфігурації_читання"/>; відбиток після хвоста <c>progress=</c> —
/// червоніє <see cref="Хвіст_незавершеного_синку_розбирається_з_відбитком_у_підписі"/>.
/// </remarks>
public sealed class SyncSignatureTests
{
    private const string Query = "SELECT ID AS EventId, StartTime, Modified FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd";

    private static readonly CalcSubjectInfo Subject = new(
        5, "STREAM_A", "Stream A", 2, "SRC", ExternalTransport.PiSqlClient, Query, ["EventId"], "StartTime", 3, "M",
        CalcSubjectGrain.Event, null, true) { SourceEntityId = 9 };

    private static readonly CalcSubjectStreamSettings Stream = new(
        9, "EventId", "Modified", "StartTime", null, null, null, CalcSubjectUnpackKind.SplitSlots, "X*", "|", true, "A");

    private static readonly CalcSubjectProjectLink Project = new(
        1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "UTC", 0, 0, 0, []);

    private static readonly CalcSubjectStreamConfig Config = new(Subject, "View_A", Stream, [new CalcSubjectSlotInfo(0, "A", "Text")], [Project]);

    public static TheoryData<string, CalcSubjectStreamConfig, string, string?> Changes => new()
    {
        { "текст запиту", Config with { Subject = Subject with { SourceQuery = Query + " AND V > 0" } }, "StartTime", null },
        { "запит прибрано (типовий)", Config with { Subject = Subject with { SourceQuery = string.Empty } }, "StartTime", null },
        { "вʼюха", Config with { ViewName = "View_B" }, "StartTime", null },
        { "перевизначення зʼявилось", Config, "StartTime", "set" },
        { "колонки ключа", Config with { Subject = Subject with { KeyColumns = ["EventId", "StartTime"] } }, "StartTime", null },
        { "колонка дати", Config with { Subject = Subject with { DateColumn = null } }, "StartTime", null },
        { "колонка діапазону", Config, "EndTime", null },
        { "колонка зміни", Config with { Stream = Stream with { ModifiedColumn = null } }, "StartTime", null },
        { "колонка ID", Config with { Stream = Stream with { EventIdColumn = "ID" } }, "StartTime", null },
        { "вид розпакування", Config with { Stream = Stream with { UnpackKind = CalcSubjectUnpackKind.None } }, "StartTime", null },
        { "шаблон розпакування", Config with { Stream = Stream with { UnpackColumnPattern = "Y*" } }, "StartTime", null },
        { "роздільник", Config with { Stream = Stream with { UnpackSeparator = ";" } }, "StartTime", null },
        { "відкидання без роздільника", Config with { Stream = Stream with { UnpackDropWithoutSeparator = false } }, "StartTime", null },
        { "ключові слоти", Config with { Stream = Stream with { UnpackKeySlots = null } }, "StartTime", null },
        { "слоти", Config with { Slots = [new CalcSubjectSlotInfo(0, "A", "Number")] }, "StartTime", null },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    public void Відбиток_змінюється_з_кожною_частиною_конфігурації_читання(string what, CalcSubjectStreamConfig changed, string rangeColumn, string? overrideStamp)
    {
        var before = SyncSignature.ConfigHash(Config, "StartTime", null);

        Assert.True(before != SyncSignature.ConfigHash(changed, rangeColumn, overrideStamp), what);
    }

    /// <summary>Те, що не змінює прочитаних рядків (назва, розклад, методологія, проєкти), відбитка не змінює; текст перевизначення — змінює.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    public void Відбиток_сталий_для_тієї_самої_конфігурації_читання()
    {
        var before = SyncSignature.ConfigHash(Config, "StartTime", null);
        var renamed = Config with
        {
            Subject = Subject with { Name = "Інша назва", MethodologyId = 8, IsActive = false },
            Stream = Stream with { ScheduleCron = "0 0 * * * ?", PermitTypeCode = "P" },
            Projects = [],
        };

        Assert.Equal(before, SyncSignature.ConfigHash(renamed, "StartTime", null));
        Assert.Equal(20, before.Length);
        Assert.NotEqual(SyncSignature.ConfigHash(Config, "StartTime", "stamp-1"), SyncSignature.ConfigHash(Config, "StartTime", "stamp-2"));
    }

    /// <summary>
    /// Відбиток — в основній частині підпису, хвіст незавершеного помісячного синку (#1139) — після неї й розбирається як раніше.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    public void Хвіст_незавершеного_синку_розбирається_з_відбитком_у_підписі()
    {
        var range = SyncRange.Union([Project]);
        var signature = SyncSignature.Build(range, utcDriver: true, SyncSignature.ConfigHash(Config, "StartTime", null));
        var progress = new SyncProgress(new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc));

        var stored = progress.ToSignature(signature);

        Assert.Equal(SyncRange.Signature(range) + CalcSubjectSyncHandler.UtcWatermarkMark + SyncSignature.ConfigMark + SyncSignature.ConfigHash(Config, "StartTime", null) + ";", signature);
        Assert.EndsWith(";delta=2026-01-05T00:00:00.0000000;", stored, StringComparison.Ordinal);
        Assert.Equal(progress, SyncProgress.Parse(stored, signature));
        Assert.Equal(new SyncProgress(progress.DoneUntilUtc, null), SyncProgress.Parse(new SyncProgress(progress.DoneUntilUtc, null).ToSignature(signature), signature));
        Assert.True(SyncSignature.IsCurrent(stored, signature));
        Assert.True(SyncSignature.IsCurrent(signature, signature));

        // Інша конфігурація — хвіст чужого підпису не продовжується.
        var other = SyncSignature.Build(range, utcDriver: true, SyncSignature.ConfigHash(Config with { ViewName = "View_B" }, "StartTime", null));
        Assert.Null(SyncProgress.Parse(stored, other));
        Assert.False(SyncSignature.IsCurrent(stored, other));
    }

    /// <summary>
    /// Підпис, записаний до появи відбитка (чинний main: діапазон + мітка UTC, з хвостом чи без), — «змінився один раз»: не
    /// чинний і не продовжуваний, без винятку. Порожній і відсутній — так само.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    [InlineData("2026-01-01T00:00:00..2027-01-01T00:00:00;")]
    [InlineData("2026-01-01T00:00:00..2027-01-01T00:00:00;tz=utc;")]
    [InlineData("2026-01-01T00:00:00..2027-01-01T00:00:00;tz=utc;progress=2026-04-01T00:00:00.0000000;delta=-;")]
    [InlineData("2026-01-01T00:00:00..2027-01-01T00:00:00;tz=utc;progress=2026-04-01T00:00:00.0000000;delta=2026-01-05T00:00:00.0000000;")]
    [InlineData("2026-01-01T00:00:00..2027-01-01T00:00:00;tz=utc;cfg=")]
    [InlineData("progress=;delta=;")]
    [InlineData("")]
    [InlineData(null)]
    public void Підпис_старого_формату_не_чинний_і_не_ламає_розбір(string? stored)
    {
        var signature = SyncSignature.Build(SyncRange.Union([Project]), utcDriver: true, SyncSignature.ConfigHash(Config, "StartTime", null));

        Assert.False(SyncSignature.IsCurrent(stored, signature));
        Assert.Null(SyncProgress.Parse(stored, signature));
    }

    /// <summary>
    /// Режим читання з конфігурації: власний ділимий запит — помісячно; неділимий і перевизначений — цілими інтервалами з
    /// причиною; власний запит без <c>@Modified</c> при колонці зміни — попередження (не відмова).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-4")]
    public void Режим_читання_і_попередження_про_Modified_з_конфігурації()
    {
        var own = StreamQueryMode.Of(Query, "StartTime", "Modified", overridden: false);
        Assert.True(own.Splittable);
        Assert.True(own.MissingModifiedFilter);
        Assert.False(own.FiltersByModified);
        // ✎ integ-pi-sync-live-load: помісячний запит читає місяць повністю і з @Modified — попередження не показується.
        Assert.Equal([StreamQueryMode.MonthlyNote], own.Notes());
        Assert.Equal(StreamQueryMode.MonthlyNote + "; 3 rows unchanged", own.WithNotes("3 rows unchanged"));

        var filtered = StreamQueryMode.Of(Query + " AND Modified >= @modified", "StartTime", "Modified", overridden: false);
        Assert.False(filtered.MissingModifiedFilter);
        Assert.True(filtered.FiltersByModified);
        Assert.Equal([StreamQueryMode.MonthlyNote], filtered.Notes());

        // Колонки зміни немає — попереджати нема про що; @Modified лише в коментарі — не рахується.
        Assert.False(StreamQueryMode.Of(Query, "StartTime", null, overridden: false).MissingModifiedFilter);
        Assert.True(StreamQueryMode.Of(Query + " -- @Modified", "StartTime", "Modified", overridden: false).MissingModifiedFilter);

        var whole = StreamQueryMode.Of(Query.Replace("StartTime < @PeriodEnd", "EndTime < @PeriodEnd", StringComparison.Ordinal), "StartTime", null, overridden: false);
        Assert.False(whole.Splittable);
        Assert.Equal([StreamQueryMode.WholeNote + " (" + StreamQueryMode.UnsafeReason + ")"], whole.Notes());

        // Цілими інтервалами і без @Modified при колонці зміни — попередження є: там @Modified звузив би читання змін.
        var wholeNoModified = StreamQueryMode.Of(Query.Replace("StartTime < @PeriodEnd", "EndTime < @PeriodEnd", StringComparison.Ordinal), "StartTime", "Modified", overridden: false);
        Assert.Equal([StreamQueryMode.WholeNote + " (" + StreamQueryMode.UnsafeReason + ")", StreamQueryMode.MissingModifiedWarning], wholeNoModified.Notes());

        var overridden = StreamQueryMode.Of(Query, "StartTime", "Modified", overridden: true);
        Assert.False(overridden.Splittable);
        Assert.False(overridden.MissingModifiedFilter);
        Assert.Equal([StreamQueryMode.WholeNote + " (" + StreamQueryMode.OverriddenReason + ")"], overridden.Notes());

        var standard = StreamQueryMode.Of(null, "StartTime", "Modified", overridden: false);
        Assert.True(standard.Splittable);
        Assert.True(standard.FiltersByModified);
        Assert.Empty(standard.Notes());
        Assert.Null(standard.WithNotes(null));
    }
}
