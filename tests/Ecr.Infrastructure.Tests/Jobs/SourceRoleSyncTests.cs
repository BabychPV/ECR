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
        Assert.Empty(query.Attributes); // атрибути — з ролей, а не з полів мапінгу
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
    public void Дельта_лише_після_прогону_цієї_ж_доби_перший_прогін_доби_повний()
    {
        var schedule = new CollectionSchedule(31, "0 * * * *");
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        Assert.Null(schedule.DeltaSince(now)); // межі ще немає

        schedule.AdvanceWatermark(Mark);
        Assert.Null(schedule.DeltaSince(now)); // ще не бігав

        schedule.MarkRun(now.AddDays(-1), null);
        Assert.Null(schedule.DeltaSince(now)); // учорашній прогін — сьогодні перший, повний

        schedule.MarkRun(now.AddHours(-1), null);
        Assert.Equal(Mark, schedule.DeltaSince(now));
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
    public void Нова_межа_максимум_часу_зміни_лише_з_повного_читання()
    {
        var roles = SourceRoleRead.Of(View())!;
        var read = new SourceEventResult([Event("a", Mark.AddHours(-2)), Event("b", Mark), Event("c", null)], false, null);

        Assert.Equal(Mark, SourceEventSyncJob.NextWatermark(roles, read, pagingTruncated: false));

        // Обрізане за стелею (порядок — за Start) могло не дочитати раніше змінених: межу не рухати.
        Assert.Null(SourceEventSyncJob.NextWatermark(roles, read with { Truncated = true }, pagingTruncated: false));
        Assert.Null(SourceEventSyncJob.NextWatermark(roles, read, pagingTruncated: true));
        Assert.Null(SourceEventSyncJob.NextWatermark(roles, read with { ErrorCode = "ECR-INT-0503" }, pagingTruncated: false));

        // Без колонки ролі ChangedAt межі немає.
        var noChanged = roles with { Columns = [.. roles.Columns.Where(c => c.Role != SourceColumnRole.ChangedAt)] };
        Assert.Null(SourceEventSyncJob.NextWatermark(noChanged, read, pagingTruncated: false));
        Assert.Null(SourceEventSyncJob.NextWatermark(null, read, pagingTruncated: false));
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
