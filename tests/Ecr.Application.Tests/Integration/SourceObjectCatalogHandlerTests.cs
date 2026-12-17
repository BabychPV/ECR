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
[Collection(SourceReadCeilingCollection.Name)]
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

    // ✎ SRC-6: власна стеля на тест — спільна (SourceReadGate.Shared) ділилася б з паралельними класами тестів.
    private readonly SourceReadGate _gate = new();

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

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("bigint")]
    [InlineData("smallint")]
    [InlineData("tinyint")]
    [InlineData("real")]
    [InlineData("numeric")]
    [InlineData("Float32")]
    [InlineData("Float64")]
    [InlineData("Int64")]
    public void Числові_типи_SQL_і_PI_дають_роль_значення(string type)
        => Assert.Equal(SourceColumnRole.Value, SourceObjectCatalogHandler.SuggestRoles([("V", type)])["V"]);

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
            _store, [_catalog], new SourceCatalogPolicy(TimeSpan.FromSeconds(10)) { Time = time }, _access, _user, _gate);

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
    public async Task Джерело_що_мовчить_і_не_слухає_токена_дає_503_за_межею_а_місце_звільняє_сирота()
    {
        // ⚠ Як ODBC PI SQL Client на напіввідкритому сокеті: блокує потік і токена не слухає (огляд #1121 MED1).
        using var driver = new ManualResetEventSlim(false);
        var calls = 0;
        _catalog.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    driver.Wait(HangGuard);
                }

                return Task.FromResult<IReadOnlyList<SourceObjectColumn>>(FlareColumns);
            });
        var time = new ManualTimeProvider();
        var policy = new SourceCatalogPolicy(TimeSpan.FromSeconds(10)) { Time = time };
        var handler = new SourceObjectCatalogHandler(_store, [_catalog], policy, _access, _user, _gate);

        var reading = handler.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default);
        await WaitUntilAsync(() => Volatile.Read(ref calls) == 1);
        time.Advance(policy.Timeout - TimeSpan.FromTicks(1));
        Assert.False(reading.IsCompleted);
        time.Advance(TimeSpan.FromTicks(1));

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => reading.WaitAsync(HangGuard));
        Assert.Equal("ECR-INT-0503", refused.ErrorCode);
        Assert.Equal("err.ECR-INT-0503.catalogTimeout", refused.Details!["messageKey"]);

        // Драйвер повернув керування — місце сироти вільне, наступне читання проходить.
        driver.Set();
        await WaitUntilAsync(() => Free() == SourceObjectCatalogHandler.MaxConcurrentReads);
        var columns = await handler.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default).WaitAsync(HangGuard);
        Assert.NotEmpty(columns);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Понад_стелю_одночасних_читань_відмова_503_одразу_а_не_ще_один_повислий_потік()
    {
        // Стеля процесу окремо від стелі користувача (SRC-6): тут один користувач може зайняти всі місця.
        var gate = new SourceReadGate(maxReadsPerUser: SourceObjectCatalogHandler.MaxConcurrentReads);
        using var driver = new ManualResetEventSlim(false);
        var calls = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _catalog.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == SourceObjectCatalogHandler.MaxConcurrentReads)
                {
                    allEntered.SetResult();
                }

                driver.Wait(HangGuard);
                return Task.FromResult<IReadOnlyList<SourceObjectColumn>>(FlareColumns);
            });
        // ⚠ Годинник керований і не рухається: реальний таймаут 10 с під навантаженням CI відмовляв утримані читання раніше за driver.Set().
        var policy = new SourceCatalogPolicy(TimeSpan.FromSeconds(10)) { Time = new ManualTimeProvider() };
        var handler = new SourceObjectCatalogHandler(_store, [_catalog], policy, _access, _user, gate);

        var held = Enumerable.Range(0, SourceObjectCatalogHandler.MaxConcurrentReads)
            .Select(_ => handler.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default))
            .ToList();
        await allEntered.Task.WaitAsync(HangGuard);

        var busy = await Assert.ThrowsAsync<BusinessRuleException>(
            () => handler.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default).WaitAsync(HangGuard));
        Assert.Equal("err.ECR-INT-0503.catalogUnavailable", busy.Details!["messageKey"]);
        Assert.Equal(SourceObjectCatalogHandler.MaxConcurrentReads, Volatile.Read(ref calls));

        driver.Set();
        await Task.WhenAll(held).WaitAsync(HangGuard);
        Assert.Equal(SourceObjectCatalogHandler.MaxConcurrentReads, gate.FreeReads);
    }

    /// <summary>
    /// ✎ SRC-6: один користувач займає не більше <see cref="SourceReadGate.DefaultMaxReadsPerUser"/> місць — його вкладки чи
    /// скрипт не забирають усю стелю процесу в інших; інший користувач у цей час читає.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Один_користувач_понад_свою_стелю_503_а_інший_читає()
    {
        const int other = 12;
        using var driver = new ManualResetEventSlim(false);
        var calls = 0;
        _catalog.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) <= SourceReadGate.DefaultMaxReadsPerUser)
                {
                    driver.Wait(HangGuard);
                }

                return Task.FromResult<IReadOnlyList<SourceObjectColumn>>(FlareColumns);
            });
        var otherUser = Substitute.For<ICurrentUser>();
        otherUser.UserId.Returns(other);
        _access.BuildProfileAsync(other, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = other }.Permission("Integration.Manage").Build());
        var mine = Handler();

        var held = Enumerable.Range(0, SourceReadGate.DefaultMaxReadsPerUser)
            .Select(_ => mine.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default))
            .ToList();
        await WaitUntilAsync(() => Volatile.Read(ref calls) == SourceReadGate.DefaultMaxReadsPerUser);

        var busy = await Assert.ThrowsAsync<BusinessRuleException>(
            () => mine.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default).WaitAsync(HangGuard));
        Assert.Equal("err.ECR-INT-0503.catalogUnavailable", busy.Details!["messageKey"]);

        var theirs = new SourceObjectCatalogHandler(
            _store, [_catalog], new SourceCatalogPolicy(TimeSpan.FromSeconds(10)), _access, otherUser, _gate);
        Assert.NotEmpty(await theirs.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default).WaitAsync(HangGuard));

        driver.Set();
        await Task.WhenAll(held).WaitAsync(HangGuard);
        Assert.Equal(0, _gate.HeldBy(Actor));
        Assert.Equal(SourceReadGate.DefaultMaxReads, _gate.FreeReads);
    }

    private int Free() => _gate.FreeReads;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + HangGuard;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "умова не настала за межу тесту");
            await Task.Delay(10);
        }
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

    /// <summary>
    /// ✎ all1217-pi-data-flow (PI-FLOW v2): «реальні значення» шаблону елементів — адаптер отримує шаблон, атрибути (без
    /// повторів) і елемент; разом із вʼюхою чи без атрибутів — 422 ДО звернення до PI. Мутація: прибрати гілку Template у
    /// PreviewAsync → червоне (вʼюхи й запиту немає → 422).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task PIFLOW2_перегляд_шаблону_передає_шаблон_атрибути_й_елемент()
    {
        SourcePreviewQuery? seen = null;
        _catalog.PreviewAsync(SourceId, Arg.Do<SourcePreviewQuery>(q => seen = q), Arg.Any<CancellationToken>()).Returns(
            new SourcePreview([new("Element", "String"), new("CalculatedFlow", "Double")], [["1300-EDV-001", 12.5]], false));

        var preview = await Handler().PreviewAsync(
            SourceId,
            new SourceObjectPreviewRequest(null, null, 5, null, null, " FlareValve_EDV ", ["CalculatedFlow", "calculatedflow", "Area"], "d8460e62"),
            default);

        Assert.Equal(("FlareValve_EDV", "d8460e62", 5), (seen!.Template, seen.ElementId, seen.Rows));
        Assert.Equal(["CalculatedFlow", "Area"], seen.Attributes);
        Assert.Null(seen.View);
        Assert.Null(seen.Sql);
        Assert.Equal(["Element", "CalculatedFlow"], preview.Columns.Select(c => c.Name));
        Assert.All(preview.Columns, c => Assert.Null(c.SuggestedRole));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 21)]
    public async Task PIFLOW2_перегляд_шаблону_з_вʼюхою_чи_без_атрибутів_422_до_PI(bool withView, int attributes)
    {
        var names = Enumerable.Range(0, attributes).Select(i => $"A{i}").ToList();

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().PreviewAsync(
            SourceId, new SourceObjectPreviewRequest(withView ? View : null, null, 5, null, null, "T", names, null), default));

        Assert.Equal("err.ECR-REQ-0422.catalogQueryInvalid", error.Details!["messageKey"]);
        await _catalog.DidNotReceive().PreviewAsync(Arg.Any<int>(), Arg.Any<SourcePreviewQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task PIFLOW2_шляхи_елемента_з_адаптера_і_лише_з_правом()
    {
        _catalog.ElementPathsAsync(SourceId, "d8460e62", Arg.Any<CancellationToken>()).Returns([@"\Flaring\A\1300-EDV-001"]);

        var paths = await Handler().ElementPathsAsync(SourceId, " d8460e62 ", default);
        Assert.Equal("d8460e62", paths.ElementId);
        Assert.Equal([@"\Flaring\A\1300-EDV-001"], paths.Paths);

        await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().ElementPathsAsync(SourceId, "  ", default));

        Allow();
        await Assert.ThrowsAnyAsync<Exception>(() => Handler().ElementPathsAsync(SourceId, "d8460e62", default));
        await _catalog.Received(1).ElementPathsAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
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
        => new(_store, [_catalog], new SourceCatalogPolicy(TimeSpan.FromSeconds(10)), _access, _user, _gate);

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
