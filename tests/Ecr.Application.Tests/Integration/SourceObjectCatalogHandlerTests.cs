using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// ✎ integ-pi-source-wizard (lane 1, AC-0/AC-1): колонки вʼюхи RTQP з підказками ролей і попередній перегляд — фейковий PI
/// (<see cref="ISourceObjectCatalog"/>), колонки — як у живої <c>FlareEventFull_Manual_V</c> 11.12.
/// </summary>
public sealed class SourceObjectCatalogHandlerTests
{
    private const int Actor = 11;
    private const int SourceId = 4;
    private const string View = "FlareEventFull_Manual_V";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    /// <summary>Колонки живої вʼюхи (перші 8 із 18) — форма відповіді <c>GetSchema("Columns")</c> PI SQL Client.</summary>
    private static readonly SourceObjectColumn[] FlareColumns =
    [
        new("ID", "Guid", false, 1),
        new("Modified", "DateTime", false, 2),
        new("StartTime", "DateTime", false, 3),
        new("EndTime", "DateTime", true, 4),
        new("Name", "String", false, 5),
        new("EventFrameID", "Guid", false, 6),
        new("Duration", "Int64", true, 9),
        new("AdjustedV", "Double", true, 18),
    ];

    private readonly IDataSourceStore _store = Substitute.For<IDataSourceStore>();
    private readonly ISourceObjectCatalog _catalog = Substitute.For<ISourceObjectCatalog>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();

    public SourceObjectCatalogHandlerTests()
    {
        _user.UserId.Returns(Actor);
        Allow("Integration.Manage");
        _catalog.Transport.Returns(ExternalTransport.PiSqlClient);
        UseSource(ExternalTransport.PiSqlClient);

        _catalog.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, Arg.Any<CancellationToken>()).Returns(FlareColumns);
        _catalog.PreviewAsync(SourceId, Arg.Any<SourcePreviewQuery>(), Arg.Any<CancellationToken>()).Returns(new SourcePreview(
            [new("ID", "Guid"), new("Modified", "DateTime"), new("StartTime", "DateTime"), new("AdjustedV", "Double")],
            [["03c48bab-f569-11f1-b85a-ac675d0aac34", new DateTime(2026, 12, 11), new DateTime(2023, 2, 21), 1.5]],
            false));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task AC0_колонки_вʼюхи_з_ролями_ID_Key_StartTime_Start_Modified_ChangedAt()
    {
        var columns = await Handler().ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default);

        var roles = columns.ToDictionary(c => c.Name, c => c.SuggestedRole);
        Assert.Equal(SourceColumnRole.Key, roles["ID"]);
        Assert.Equal(SourceColumnRole.Start, roles["StartTime"]);
        Assert.Equal(SourceColumnRole.End, roles["EndTime"]);
        Assert.Equal(SourceColumnRole.ChangedAt, roles["Modified"]);
        Assert.Equal(SourceColumnRole.Text, roles["Name"]);
        Assert.Equal(SourceColumnRole.Value, roles["AdjustedV"]);
        Assert.Equal(SourceColumnRole.Value, roles["Duration"]);

        // Другий GUID — не другий ключ: «не читати», людина вирішує сама.
        Assert.Null(roles["EventFrameID"]);
        Assert.Single(columns, c => c.SuggestedRole == SourceColumnRole.Key);
        Assert.Equal(FlareColumns.Select(c => c.Name), columns.Select(c => c.Name));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Ключ_за_пріоритетом_імені_а_параметр_функції_без_ролі()
    {
        var roles = SourceObjectCatalogHandler.SuggestRoles(
            [("EventFrameID", "Guid"), ("EventId", "String"), ("Volume", "Double"), ("Flag", "Boolean")]);

        Assert.Equal(SourceColumnRole.Key, roles["EventId"]);
        Assert.False(roles.ContainsKey("EventFrameID"));
        Assert.False(roles.ContainsKey("Flag"));
        Assert.Equal(SourceColumnRole.Value, roles["Volume"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Параметри_табличної_функції_ролі_не_отримують()
    {
        _catalog.ColumnsAsync(SourceId, SourceCatalogKinds.TableFunction, "F", Arg.Any<CancellationToken>()).Returns(
            [new SourceObjectColumn("StartTime", "DateTime", false, 1, IsParameter: true), new SourceObjectColumn("StartTime2", "DateTime", true, 2)]);

        var columns = await Handler().ColumnsAsync(SourceId, SourceCatalogKinds.TableFunction, "F", default);

        Assert.Null(columns[0].SuggestedRole);
        Assert.True(columns[0].IsParameter);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task AC1_перегляд_вʼюхи_5_рядків_від_найновішого_за_StartTime()
    {
        var preview = await Handler().PreviewAsync(SourceId, new SourceObjectPreviewRequest(View, null, null, null, null), default);

        await _catalog.Received(1).PreviewAsync(
            SourceId,
            Arg.Is<SourcePreviewQuery>(q => q.View == View && q.Sql == null && q.Rows == 5 && q.OrderDescColumn == "StartTime"),
            Arg.Any<CancellationToken>());
        Assert.Single(preview.Rows);
        Assert.Equal(SourceColumnRole.Key, preview.Columns[0].SuggestedRole);
        Assert.Equal(SourceColumnRole.ChangedAt, preview.Columns[1].SuggestedRole);
        Assert.True(preview.ElapsedMs >= 0);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Перегляд_вʼюхи_без_колонки_початку_без_сортування()
    {
        _catalog.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, "Dict_V", Arg.Any<CancellationToken>())
            .Returns([new SourceObjectColumn("ID", "Guid", false, 1), new SourceObjectColumn("Name", "String", false, 2)]);

        await Handler().PreviewAsync(SourceId, new SourceObjectPreviewRequest("Dict_V", null, 3, null, null), default);

        await _catalog.Received(1).PreviewAsync(
            SourceId, Arg.Is<SourcePreviewQuery>(q => q.OrderDescColumn == null && q.Rows == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Власний_запит_з_вікном_за_замовчуванням_31_день_до_зараз()
    {
        var time = new ManualTimeProvider();
        var now = time.GetUtcNow().UtcDateTime;
        var handler = new SourceObjectCatalogHandler(
            _store, [_catalog], new SourceCatalogPolicy(TimeSpan.FromSeconds(10)) { Time = time }, _access, _user);

        await handler.PreviewAsync(SourceId, new SourceObjectPreviewRequest(null, "SELECT * FROM T", 10, null, null), default);

        await _catalog.Received(1).PreviewAsync(
            SourceId,
            Arg.Is<SourcePreviewQuery>(q => q.View == null && q.Sql == "SELECT * FROM T" && q.Rows == 10
                                            && q.ToUtc == now && q.FromUtc == now.AddDays(-SourceObjectCatalogHandler.DefaultWindowDays)),
            Arg.Any<CancellationToken>());
        await _catalog.DidNotReceiveWithAnyArgs().ColumnsAsync(default, default!, default!, default);
    }

    public static TheoryData<string?, string?, int?> InvalidPreviews => new()
    {
        { null, null, null },
        { View, "SELECT 1", null },
        { View, null, 0 },
        { View, null, SourceObjectCatalogHandler.MaxRows + 1 },
        { new string('v', SourceObjectCatalogHandler.MaxNameLength + 1), null, null },
        { "bad\u0001name", null, null },
        { null, new string('s', SourceObjectCatalogHandler.MaxSqlLength + 1), null },
    };

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [MemberData(nameof(InvalidPreviews))]
    public async Task Некоректний_перегляд_422_без_звернення_до_PI(string? view, string? sql, int? rows)
    {
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().PreviewAsync(SourceId, new SourceObjectPreviewRequest(view, sql, rows, null, null), default));

        Assert.Equal("err.ECR-REQ-0422.catalogQueryInvalid", refused.Details!["messageKey"]);
        await _catalog.DidNotReceiveWithAnyArgs().PreviewAsync(default, default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Вікно_навиворіт_422()
    {
        var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().PreviewAsync(SourceId, new SourceObjectPreviewRequest(null, "SELECT 1", 5, at, at), default));

        Assert.Equal("err.ECR-REQ-0422.catalogQueryInvalid", refused.Details!["messageKey"]);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("Element", View)]
    [InlineData(SourceCatalogKinds.TemplateView, "")]
    [InlineData(null, View)]
    public async Task Колонки_лише_вʼюхи_чи_функції_з_іменем(string? kind, string name)
    {
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().ColumnsAsync(SourceId, kind, name, default));

        Assert.Equal("err.ECR-REQ-0422.catalogQueryInvalid", refused.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Транспорт_без_вʼюх_RTQP_422()
    {
        UseSource(ExternalTransport.PiWebApi);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default));

        Assert.Equal("err.ECR-REQ-0422.catalogQueryInvalid", refused.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Лише_View_не_бачить_колонок_і_перегляду()
    {
        Allow("Integration.View");

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default));
        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().PreviewAsync(SourceId, new SourceObjectPreviewRequest(View, null, null, null, null), default));
        await _catalog.DidNotReceiveWithAnyArgs().ColumnsAsync(default, default!, default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Джерело_що_мовчить_дає_503_за_межею_а_не_висить()
    {
        _catalog.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, Arg.Any<CancellationToken>())
            .Returns(call => Hang(call.Arg<CancellationToken>()));
        var time = new ManualTimeProvider();
        var policy = new SourceCatalogPolicy(TimeSpan.FromSeconds(10)) { Time = time };
        var handler = new SourceObjectCatalogHandler(_store, [_catalog], policy, _access, _user);

        var reading = handler.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default);
        time.Advance(policy.Timeout - TimeSpan.FromTicks(1));
        Assert.False(reading.IsCompleted);
        time.Advance(TimeSpan.FromTicks(1));

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => reading.WaitAsync(HangGuard));
        Assert.Equal("ECR-INT-0503", refused.ErrorCode);
        Assert.Equal("err.ECR-INT-0503.catalogTimeout", refused.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Обрив_транспорту_503_а_кодована_відмова_адаптера_як_є()
    {
        _catalog.PreviewAsync(SourceId, Arg.Any<SourcePreviewQuery>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("odbc link down"));
        var down = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().PreviewAsync(SourceId, new SourceObjectPreviewRequest(null, "SELECT 1", 5, null, null), default));
        Assert.Equal("err.ECR-INT-0503.catalogUnavailable", down.Details!["messageKey"]);

        var selectOnly = new BusinessRuleException(
            IExternalDataSource.QueryRefusedCode, "not select", new Dictionary<string, object?> { ["messageKey"] = "err.ECR-INT-0422.querySelectOnly" });
        _catalog.PreviewAsync(SourceId, Arg.Any<SourcePreviewQuery>(), Arg.Any<CancellationToken>()).ThrowsAsync(selectOnly);
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().PreviewAsync(SourceId, new SourceObjectPreviewRequest(null, "DELETE x", 5, null, null), default));
        Assert.Same(selectOnly, refused);
    }

    private static async Task<IReadOnlyList<SourceObjectColumn>> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        return [];
    }

    private void UseSource(ExternalTransport transport)
    {
        var source = new DataSource(
            EcrCode.Create("FLERT_REAL"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Flert_real" }),
            transport, "Driver={PI SQL Client};AF Server=pi.example;AF Database=Flaring", "DataSource.FLERT_REAL");
        typeof(Entity<int>).GetProperty("Id")!.SetValue(source, SourceId);
        _store.FindAsync(SourceId, Arg.Any<CancellationToken>()).Returns(source);
    }

    private SourceObjectCatalogHandler Handler()
        => new(_store, [_catalog], new SourceCatalogPolicy(TimeSpan.FromSeconds(10)), _access, _user);

    private void Allow(params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = Actor };
        foreach (var permission in permissions)
        {
            builder = builder.Permission(permission);
        }

        _access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>()).Returns(builder.Build());
    }
}
