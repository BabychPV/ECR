using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// ✎ integ-pi-source-wizard lane 5 (AC-5): призначення A — поля потоку розрахунку з ролей колонок сутності і «Add input from
/// PI»: джерело потоку — з ролей, решта конфігурації (методологія, проєкти, правила, розклад, вихідні колонки) — без змін.
/// </summary>
public sealed class SourceStreamFromRolesTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Ролі_дають_ID_ключ_діапазон_дату_водяний_знак_і_колонки_вигляду()
    {
        var roles = SourceStreamFromRolesHandler.FromRoles(Entity(SourceReadMethod.View, null));

        Assert.Equal((4, 31), (roles.DataSourceId, roles.SourceEntityId));
        Assert.Equal("ID", roles.EventIdColumn);
        Assert.Equal(["ID"], roles.KeyColumns);
        Assert.Equal(("StartTime", "StartTime", "Modified"), (roles.RangeColumn, roles.DateColumn, roles.ModifiedColumn));
        Assert.Null(roles.Query); // вʼюха — типовий запит потоку
        Assert.Equal(
            [("EndTime", "End", "Date"), ("Flare", "Flare", "Text"), ("Volume", "Volume, km3", "Number"), ("Reason", "Reason", "Text")],
            roles.ViewColumns.Select(c => (c.SourceName, c.ColumnName, c.DataType)));
        Assert.All(roles.ViewColumns, c => Assert.Equal(SourceStreamFromRolesHandler.InputKind, c.Kind));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Власний_запит_іде_в_потік_як_є()
    {
        const string sql = "SELECT * FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd";
        Assert.Equal(sql, SourceStreamFromRolesHandler.FromRoles(Entity(SourceReadMethod.Sql, sql)).Query);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Сутність_без_ролей_422()
    {
        var legacy = new SourceEntity(4, "V", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        var error = Assert.Throws<DomainException>(() => SourceStreamFromRolesHandler.FromRoles(legacy));
        Assert.Equal(SourceDryRunHandler.NoColumnsKey, error.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Add_input_міняє_лише_джерело_потоку()
    {
        var current = new CalcSubjectStreamDto(
            Id: 7, Code: "STREAM_A", Name: "Stream A", DataSourceId: 2, SourceEntityId: 99, KeyColumns: ["EFID"],
            DateColumn: "DataForJoin", MethodologyId: 12, Grain: "Event", IsActive: true, EventIdColumn: "EFID",
            ModifiedColumn: "Mod", RangeColumn: "Start", ScheduleCron: "0 * * * *", PermitFormColumn: "PermitForm",
            PermitTypeCode: "PT", UnpackKind: "None", UnpackColumnPattern: null, UnpackSeparator: null,
            UnpackDropWithoutSeparator: false, UnpackKeySlots: null, Slots: [],
            RowMethodologies: [new CalcSubjectRuleDto("Flare", "Equals", "x", 13)], PermitRules: [],
            ViewColumns: [new("Input", "Old", "Old", "Text", true), new("Output", "CO2", "CO2, t", "Number", true)],
            Projects: [new CalcSubjectProjectLinkDto(5, 0, 0, [])],
            Query: "SELECT old");
        var roles = SourceStreamFromRolesHandler.FromRoles(Entity(SourceReadMethod.View, null));

        var applied = SourceStreamFromRolesHandler.Apply(current, roles);

        Assert.Equal((4, 31, "ID", "StartTime", "StartTime", "Modified", (string?)null),
            (applied.DataSourceId, applied.SourceEntityId, applied.EventIdColumn, applied.RangeColumn, applied.DateColumn, applied.ModifiedColumn, applied.Query));
        Assert.Equal(["ID"], applied.KeyColumns);
        // Не з ролей — як було.
        Assert.Equal((7, "STREAM_A", 12, "0 * * * *", "PermitForm"), (applied.Id, applied.Code, applied.MethodologyId, applied.ScheduleCron, applied.PermitFormColumn));
        Assert.Same(current.RowMethodologies, applied.RowMethodologies);
        Assert.Same(current.Projects, applied.Projects);
        // Вхідні колонки — з ролей; вихідні лишаються.
        Assert.Equal(["EndTime", "Flare", "Volume", "Reason", "CO2"], applied.ViewColumns.Select(c => c.SourceName));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Add_input_без_права_звʼязку_джерела_403_до_читання()
    {
        var sources = Substitute.For<ICollectionStore>();
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(11);
        access.BuildProfileAsync(11, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 11 }.Permission("Integration.Manage").Build());
        var handler = new SourceStreamFromRolesHandler(sources, streams: null!, access, user);

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => handler.AddInputAsync(7, new AddCalcSubjectInputRequest(31), default));
        await sources.DidNotReceiveWithAnyArgs().FindSourceEntityAsync(default, default);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("Calculation.ManageSourceBinding")] // лише право звʼязку — без Integration.Manage
    [InlineData("Integration.View")]
    public async Task Без_Integration_Manage_403_і_stream_config_і_add_input_до_читання(string only)
    {
        // ✎ огляд #1144 LOW-1.
        var sources = Substitute.For<ICollectionStore>();
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(11);
        access.BuildProfileAsync(11, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 11 }.Permission(only).Build());
        var handler = new SourceStreamFromRolesHandler(sources, streams: null!, access, user);

        var config = await Assert.ThrowsAsync<AccessDeniedException>(() => handler.GetAsync(31, default));
        Assert.Equal("Integration.Manage", config.Details!["permission"]);
        var input = await Assert.ThrowsAsync<AccessDeniedException>(
            () => handler.AddInputAsync(7, new AddCalcSubjectInputRequest(31), default));
        Assert.Equal("Integration.Manage", input.Details!["permission"]);
        await sources.DidNotReceiveWithAnyArgs().FindSourceEntityAsync(default, default);
    }

    private static SourceEntity Entity(SourceReadMethod method, string? sql)
    {
        var entity = new SourceEntity(4, "FlareEventFull_Manual_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, 31);
        entity.ConfigureColumns(
            method,
            sql,
            [
                ("ID", SourceColumnRole.Key, "EventId", "Guid"),
                ("StartTime", SourceColumnRole.Start, "StartTime", "DateTime"),
                ("EndTime", SourceColumnRole.End, "End", "DateTime"),
                ("Modified", SourceColumnRole.ChangedAt, "Modified", "DateTime"),
                ("Flare", SourceColumnRole.Dimension, "Flare", "String"),
                ("Volume", SourceColumnRole.Value, "Volume, km3", "Double"),
                ("Reason", SourceColumnRole.Text, "Reason", "String"),
            ]);
        return entity;
    }
}
