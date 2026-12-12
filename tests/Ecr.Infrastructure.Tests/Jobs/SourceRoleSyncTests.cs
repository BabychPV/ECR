using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-pi-source-wizard lane 3 (AC-3c, AC-R): синк подій сутності з ролями — запит за ролями, дельта лише в межах доби
/// після повного прогону, межа рухається лише вперед і лише після повного за стелею читання; сутності без ролей — як раніше.
/// </summary>
public sealed class SourceRoleSyncTests
{
    private const string Requirement = "ФВ-13.13";

    private static readonly DateTime From = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Mark = new(2026, 12, 11, 15, 54, 0, DateTimeKind.Utc);

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Сутність_з_ролями_читається_за_ролями_а_без_ролей_як_раніше()
    {
        var view = View();
        var roles = SourceRoleRead.Of(view, Mark)!;

        var query = SourceEventSyncJob.QueryOf(view, 5, From, From.AddDays(30), [new("Flow", SourceEventAttributeScope.Event)], roles);
        Assert.Same(roles, query.Roles);
        // ✎ огляд #1144 MED-1: поля/звуження мапінгів ідуть разом із ролями — адаптер читає обидва набори.
        Assert.Equal([new SourceEventAttributeRef("Flow", SourceEventAttributeScope.Event)], query.Attributes);
        Assert.True(roles.IsDelta);
        Assert.Equal(["ID", "StartTime", "Modified", "Volume"], roles.Columns.Select(c => c.ColumnName));

        var legacy = new SourceEntity(1, "Legacy_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        Assert.Null(SourceRoleRead.Of(legacy, Mark));
        Assert.Null(SourceEventSyncJob.QueryOf(legacy, 5, From, From.AddDays(1), [new("Flow", SourceEventAttributeScope.Event)]).Roles);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Вʼюха_за_ролями_не_ключується_повторно_а_шаблон_ключується()
    {
        var keyed = View(key: "FlareCode");
        Assert.Equal("FlareCode", keyed.KeyAttribute);
        Assert.Null(SourceEventSyncJob.KeyAttributeOf(keyed, SourceRoleRead.Of(keyed)));
        Assert.Equal("FlareCode", SourceEventSyncJob.KeyAttributeOf(keyed, null));

        var template = new SourceEntity(1, "FlareEventFull_Manual", RegistrySourceKind.External, SourceEntityKind.EventTemplate);
        template.ConfigureColumns(
            SourceReadMethod.Template, null,
            [("FlareCode", SourceColumnRole.Key, "Code", null), ("StartTime", SourceColumnRole.Start, "Start", null)]);
        Assert.Equal("FlareCode", SourceEventSyncJob.KeyAttributeOf(template, SourceRoleRead.Of(template)));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Дельта_лише_після_успішного_повного_читання_цієї_ж_доби()
    {
        var schedule = new CollectionSchedule(31, "0 * * * *");
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        Assert.Null(schedule.DeltaSince(now)); // межі ще немає

        schedule.AdvanceWatermark(Mark); // 11.12 — учорашнє повне читання
        Assert.Null(schedule.DeltaSince(now));

        // ✎ огляд #1144 MED-2: постановка в чергу (LastRunAt) сьогодні — ще не доказ повного читання: збій чи злиття
        // повного прогону не має робити решту доби дельтою.
        schedule.MarkRun(now.AddHours(-1), null);
        Assert.Null(schedule.DeltaSince(now));

        var fullRead = now.AddHours(-2);
        schedule.AdvanceWatermark(fullRead); // синк після успішного повного читання
        Assert.Equal(fullRead, schedule.DeltaSince(now));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Межа_рухається_лише_вперед()
    {
        var schedule = new CollectionSchedule(31, "0 * * * *");
        schedule.AdvanceWatermark(Mark);
        schedule.AdvanceWatermark(Mark.AddDays(-3));
        Assert.Equal(Mark, schedule.Watermark);

        schedule.AdvanceWatermark(Mark.AddMinutes(1));
        Assert.Equal(Mark.AddMinutes(1), schedule.Watermark);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Нова_межа_момент_повного_читання_лише_з_успішного_повного()
    {
        var roles = SourceRoleRead.Of(View())!;
        var read = new SourceEventResult([Event("a", Mark.AddHours(-2)), Event("b", Mark), Event("c", null)], false, null);
        var started = Mark.AddHours(3);
        var expected = started - SourceEventSyncJob.FullReadClockMargin;

        Assert.Equal(expected, SourceEventSyncJob.NextWatermark(roles, read, false, started));

        // Обрізане за стелею (порядок — за Start) могло не дочитати раніше змінених: межу не рухати.
        Assert.Null(SourceEventSyncJob.NextWatermark(roles, read with { Truncated = true }, false, started));
        Assert.Null(SourceEventSyncJob.NextWatermark(roles, read, true, started));
        Assert.Null(SourceEventSyncJob.NextWatermark(roles, read with { ErrorCode = "ECR-INT-0503" }, false, started));

        // ✎ огляд #1144 MED-2: дельта — не повне читання (зниклих не доводить), межу не рухає.
        var delta = SourceRoleRead.Of(View(), Mark)!;
        Assert.True(delta.IsDelta);
        Assert.Null(SourceEventSyncJob.NextWatermark(delta, read, false, started));

        // Без колонки ролі ChangedAt межі немає.
        var noChanged = roles with { Columns = [.. roles.Columns.Where(c => c.Role != SourceColumnRole.ChangedAt)] };
        Assert.Null(SourceEventSyncJob.NextWatermark(noChanged, read, false, started));
        Assert.Null(SourceEventSyncJob.NextWatermark(null, read, false, started));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Власний_запит_без_Modified_не_дельта()
    {
        // ✎ огляд #1144 MED-2: запит без @Modified читає все вікно — це повне читання, зниклі визначаються.
        var entity = new SourceEntity(1, "Flare_Sql", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        Configure(entity, "SELECT ID, StartTime, Modified FROM [Master].[Element].[E] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd");
        Assert.False(SourceRoleRead.Of(entity, Mark)!.IsDelta);

        Configure(entity, "SELECT ID, StartTime, Modified FROM [Master].[Element].[E] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Modified >= @Modified");
        Assert.True(SourceRoleRead.Of(entity, Mark)!.IsDelta);

        static void Configure(SourceEntity e, string sql)
            => e.ConfigureColumns(
                SourceReadMethod.Sql, sql,
                [
                    ("ID", SourceColumnRole.Key, "EventId", "Guid"),
                    ("StartTime", SourceColumnRole.Start, "StartTime", "DateTime"),
                    ("Modified", SourceColumnRole.ChangedAt, "Modified", "DateTime"),
                ]);
    }

    private static SourceEvent Event(string id, DateTime? modified)
        => new(id, "V", null, From, null, modified, null, null, []);

    private static SourceEntity View(string key = "ID")
    {
        var entity = new SourceEntity(1, "FlareEventFull_Manual_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        entity.ConfigureColumns(
            SourceReadMethod.View,
            null,
            [
                (key, SourceColumnRole.Key, "EventId", "Guid"),
                ("StartTime", SourceColumnRole.Start, "StartTime", "DateTime"),
                ("Modified", SourceColumnRole.ChangedAt, "Modified", "DateTime"),
                ("Volume", SourceColumnRole.Value, "Volume", "Double"),
            ]);
        return entity;
    }
}
