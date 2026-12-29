using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ fx-calc-streams-live-ready (AC-1): запит потоку — частина визначення: збереження перевіряє колонки конфігурації на
/// перших рядках ТОГО САМОГО запиту, яким читатиме синк (ключ перевизначення потоку → збережений запит), а запит без меж
/// періоду відхиляється.
/// </summary>
/// <remarks>
/// Мутації (докази): перевірка на сирій вʼюсі (<c>ReadPreviewAsync</c>) замість запиту — червоніє
/// <see cref="Колонки_перевіряються_на_рядках_власного_запиту_потоку"/> (у вʼюсі немає псевдоніма EFID); без перевірки меж —
/// червоніє <see cref="Запит_без_меж_періоду_відхиляється"/>.
/// </remarks>
public sealed class CalcSubjectStreamQueryTests
{
    private const int UserId = 3;
    private const string Query = "SELECT ID AS EFID, StartTime, Modified FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-1")]
    public async Task Колонки_перевіряються_на_рядках_власного_запиту_потоку()
    {
        var (service, admin, view) = Create();

        await service.CreateAsync(Config(Query), default);

        var call = Assert.Single(view.Calls);
        Assert.Equal((CalcSubjectStreamService.ValidateQueryKey, Query), (call.QueryKey, call.Fallback));
        Assert.Equal(CalcSubjectSyncHandler.NoWatermark, call.Parameters["Modified"]);
        await admin.Received(1).SaveAsync(null, Arg.Is<CalcSubjectStreamDto>(c => c.Query == Query), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-1")]
    public async Task Колонки_якої_запит_не_повертає_відхиляються_з_полем()
    {
        var (service, admin, view) = Create();
        view.Columns = ["ID", "StartTime", "Modified"];

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => service.CreateAsync(Config(Query), default));

        Assert.Equal("eventIdColumn", error.Details!["field"]);
        Assert.Contains("Запит потоку", error.Message, StringComparison.Ordinal);
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-1")]
    public async Task Запит_без_меж_періоду_відхиляється()
    {
        var (service, admin, view) = Create();

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => service.CreateAsync(Config("SELECT ID AS EFID, StartTime, Modified FROM [Master].[Category].[V]"), default));

        Assert.Equal("query", error.Details!["field"]);
        Assert.Empty(view.Calls);
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_запиту_перевірка_на_типовому_запиті_вʼюхи()
    {
        var (service, _, view) = Create();

        await service.CreateAsync(Config(null), default);

        Assert.Equal("VIEW V", Assert.Single(view.Calls).Fallback);
    }

    /// <summary>✎ огляд #1118 LOW-3: перевизначення з налаштувань сервера позначено для екрана й не підміняє перевірку.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-LOW-3")]
    public async Task Перевизначений_налаштуваннями_запит_позначено_а_перевіряється_збережуваний()
    {
        var (service, _, view) = Create();
        view.Overrides.Add(RunCalcSubjectHandler.QueryKeyPrefix + "S_A");

        var saved = await service.CreateAsync(Config(Query), default);

        Assert.True(saved.QueryOverridden);
        Assert.Equal((CalcSubjectStreamService.ValidateQueryKey, Query), (Assert.Single(view.Calls).QueryKey, view.Calls[0].Fallback));
        view.Overrides.Clear();
        Assert.False((await service.GetAsync(11, default)).QueryOverridden);
    }

    /// <summary>✎ огляд #1118 LOW-1: межі періоду рахуються лише як параметри — не в коментарі, літералі чи імені в дужках.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-LOW-1")]
    [InlineData("SELECT ID AS EFID FROM V WHERE StartTime >= @PeriodStart AND StartTime < @periodend", true)]
    [InlineData("SELECT ID AS EFID FROM V -- @PeriodStart @PeriodEnd", false)]
    [InlineData("SELECT ID AS EFID FROM V /* @PeriodStart */ WHERE StartTime < @PeriodEnd", false)]
    [InlineData("SELECT ID AS EFID, N'@PeriodStart' AS x FROM V WHERE StartTime < @PeriodEnd", false)]
    [InlineData("SELECT [@PeriodStart], ID AS EFID FROM V WHERE StartTime < @PeriodEnd", false)]
    [InlineData("SELECT ID AS EFID FROM V WHERE StartTime >= @PeriodStartX AND StartTime < @PeriodEnd", false)]
    public void Межі_періоду_рахуються_лише_як_параметри_запиту(string query, bool expected)
        => Assert.Equal(expected, CalcSubjectSyncHandler.HasPeriodBounds(query));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-LOW-1")]
    public async Task Межі_лише_в_коментарі_відхиляються_при_збереженні()
    {
        var (service, admin, view) = Create();

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => service.CreateAsync(Config("SELECT ID AS EFID, StartTime, Modified FROM V -- WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"), default));

        Assert.Equal("query", error.Details!["field"]);
        Assert.Empty(view.Calls);
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
    }

    /// <summary>✎ fx-live-b64-meds AC-2: розрахунок без потоку — порожній ланцюг (200), а не 404 на кожне відкриття сторінки.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "FX-LIVE-B64-AC-2")]
    public async Task Ланцюг_суб_єкта_без_потоку_порожній_а_не_404()
    {
        var (service, _, _) = Create();

        var chain = await service.PipelineAsync(99, default);

        Assert.Equal(99, chain.SubjectId);
        Assert.Empty(chain.Steps);
    }

    /// <summary>
    /// SRC-5: розклад синку потоку не частіший за <see cref="CalcSubjectStreamService.MinSyncInterval"/> — кожен прохід
    /// читає зовнішнє джерело й ставить перерахунки; Quartz сам приймав і «* * * * * ?» (щосекунди).
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(1)]
    [InlineData(299)]
    public async Task Розклад_частіший_за_мінімум_відхиляється_з_полем(int seconds)
    {
        var jobs = Scheduler(TimeSpan.FromSeconds(seconds));
        var (service, admin, _) = Create(jobs);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => service.CreateAsync(Config(Query) with { ScheduleCron = "* * * * * ?" }, default));

        Assert.Equal("scheduleCron", error.Details!["field"]);
        Assert.Equal(CalcSubjectStreamService.InvalidKey, error.Details["messageKey"]);
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
        await jobs.DidNotReceiveWithAnyArgs().ScheduleAsync<ICalcSubjectSyncJob>(default!, default, default);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(300)]
    [InlineData(86400)]
    public async Task Розклад_не_частіший_за_мінімум_приймається(int seconds)
    {
        var (service, admin, _) = Create(Scheduler(TimeSpan.FromSeconds(seconds)));

        await service.CreateAsync(Config(Query) with { ScheduleCron = "0 0/5 * * * ?" }, default);

        await admin.ReceivedWithAnyArgs(1).SaveAsync(default, default!, default);
    }

    /// <summary>fx-stream-clone-viewcolumns-422: only Input view columns must be columns of the stream query.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("Output", "ANY_OUTPUT", null)]
    [InlineData("Permit", "PermitNumber", null)]
    [InlineData("Permit", "Volume", "viewColumns.sourceName")]
    [InlineData("Service", "Nope", "viewColumns.sourceName")]
    [InlineData("Input", "Nope", "viewColumns.sourceName")]
    [InlineData("Other", "EFID", "viewColumns.kind")]
    public async Task View_column_source_is_checked_by_its_kind(string kind, string source, string? refusedField)
    {
        var (service, admin, _) = Create();
        var config = Config(Query) with { ViewColumns = [new CalcSubjectViewColumnDto(kind, source, "Col", "Text", true)] };

        if (refusedField is null)
        {
            await service.CreateAsync(config, default);
            await admin.ReceivedWithAnyArgs(1).SaveAsync(default, default!, default);
            return;
        }

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => service.CreateAsync(config, default));
        Assert.Equal(refusedField, error.Details!["field"]);
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
    }

    private static IBackgroundJobScheduler Scheduler(TimeSpan shortest)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.IsValidCron(Arg.Any<string>(), out Arg.Any<string?>()).Returns(true);
        jobs.ShortestCronInterval(Arg.Any<string>()).Returns(shortest);
        return jobs;
    }

    /// <summary>
    /// ✎ SRC-4/AZ-4: потік задає методологію, правила й проєкти розрахунку, а синк ставить перерахунки — одного
    /// <c>Integration.Manage</c> мало: потрібне ще право прив'язки джерел (<c>Calculation.ManageSourceBinding</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Запис_і_синк_без_права_прив_язки_джерел_403()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var (service, admin, view) = Create(jobs, CalcSubjectStreamService.ManagePermission, CalcSubjectService.ViewPermission);

        await Assert.ThrowsAsync<AccessDeniedException>(() => service.CreateAsync(Config(Query), default));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.UpdateAsync(11, Config(Query), default));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.StartSyncAsync(11, default));

        Assert.Empty(view.Calls);
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectSyncJob>(default!, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Право_прив_язки_без_права_інтеграції_теж_403()
    {
        var (service, admin, _) = Create(null, CalcSubjectService.ViewPermission, CalcSubjectStreamService.SourceBindingPermission);

        await Assert.ThrowsAsync<AccessDeniedException>(() => service.CreateAsync(Config(Query), default));
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
    }

    /// <summary>✎ SRC-4/AZ-4: <c>Calculation.View</c> бачить конфігурацію розрахунку, але не текст запиту до джерела.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(false, CalcSubjectService.ViewPermission)]
    [InlineData(true, CalcSubjectService.ViewPermission, CalcSubjectStreamService.IntegrationViewPermission)]
    [InlineData(true, CalcSubjectService.ViewPermission, CalcSubjectStreamService.ManagePermission)]
    public async Task Запит_потоку_бачить_лише_право_інтеграції(bool seesQuery, params string[] permissions)
    {
        var (service, _, view) = Create(null, permissions);
        view.Overrides.Add(RunCalcSubjectHandler.QueryKeyPrefix + "S_A");

        var stream = await service.GetAsync(11, default);

        Assert.Equal(seesQuery ? Query : null, stream.Query);
        Assert.Equal(seesQuery, stream.QueryOverridden);
        Assert.Equal("S_A", stream.Code);
        Assert.Equal("EFID", stream.EventIdColumn);
    }

    /// <summary>D04: the code of a stream does not change after the creation; another one is refused at its field, not dropped in silence.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("S_B", false)]
    [InlineData("s_a", false)]
    [InlineData(" S_A ", true)]
    public async Task Another_code_of_an_existing_stream_is_refused_at_its_field(string code, bool accepted)
    {
        var (service, admin, view) = Create();
        var config = Config(Query) with { Code = code };

        if (accepted)
        {
            await service.UpdateAsync(11, config, default);
            await admin.ReceivedWithAnyArgs(1).SaveAsync(default, default!, default);
            return;
        }

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => service.UpdateAsync(11, config, default));

        Assert.Equal("code", error.Details!["field"]);
        Assert.Equal("err.ECR-CALC-0422.calcSubjectCodeFixed", error.Details["messageKey"]);
        Assert.Equal("S_A", error.Details["code"]);
        Assert.Empty(view.Calls);
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
    }

    private static AccessProfile Profile(IEnumerable<string> permissions)
    {
        var builder = new AccessBuilder { UserId = UserId };
        foreach (var permission in permissions)
        {
            builder = builder.Permission(permission);
        }

        return builder.Build();
    }

    private static CalcSubjectStreamDto Config(string? query)
        => new(
            null, "S_A", "Stream A", 2, 9, ["EFID"], "StartTime", 4, "Event", true, "EFID", "Modified", "StartTime", null, null, null,
            "None", null, null, false, null, [], [], [], [], [], query);

    private static (CalcSubjectStreamService Service, ICalcSubjectStreamAdminStore Admin, FakeView View) Create(
        IBackgroundJobScheduler? jobs = null, params string[] permissions)
    {
        var admin = Substitute.For<ICalcSubjectStreamAdminStore>();
        admin.FindViewAsync(2, 9, Arg.Any<CancellationToken>()).Returns((ExternalTransport.PiSqlClient, "V"));
        admin.MissingMethodologiesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);
        admin.MissingProjectsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);
        admin.SaveAsync(null, Arg.Any<CalcSubjectStreamDto>(), Arg.Any<CancellationToken>()).Returns(11);
        admin.LoadAsync(11, Arg.Any<CancellationToken>()).Returns(ci => Config(Query) with { Id = 11 });

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Profile(permissions.Length > 0
                ? permissions
                : [CalcSubjectStreamService.ManagePermission, CalcSubjectService.ViewPermission, CalcSubjectStreamService.SourceBindingPermission]));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc));
        var view = new FakeView();
        var service = new CalcSubjectStreamService(
            admin, Substitute.For<ICalcSubjectSyncStore>(), [view], [view], access, user, jobs ?? Substitute.For<IBackgroundJobScheduler>(), clock);
        return (service, admin, view);
    }

    private sealed class FakeView : IExternalTableSource, IExternalEventIdSource
    {
        public IReadOnlyList<string> Columns { get; set; } = ["EFID", "StartTime", "Modified"];

        public List<(string QueryKey, string? Fallback, IReadOnlyDictionary<string, object?> Parameters)> Calls { get; } = [];

        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public string DefaultRangeColumn => "StartTime";

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
        {
            Calls.Add((queryKey, fallbackQuery, parameters));
            return Task.FromResult(new ExternalTable([.. Columns], [], false));
        }

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => "VIEW " + view;

        public HashSet<string> Overrides { get; } = new(StringComparer.Ordinal);

        public Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct) => Task.FromResult(Overrides.Contains(queryKey));
    }
}
