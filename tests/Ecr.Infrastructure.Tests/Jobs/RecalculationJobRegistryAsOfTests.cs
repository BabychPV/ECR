// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobRegistryAsOfTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Задача перерахунку передає оркестратору момент знімка довідників СВОГО прогону —
/// <c>CalculationRun.RegistryAsOfUtc</c> (RT-23a, FEATURE-REGISTRY-TABLES §5.7, AC-7).
/// </summary>
/// <remarks>
/// ⛔ Без цього оркестратор читав би довідники на поточний момент, і повтор прогону
/// після правки складу дав би інші числа — саме те, що <c>RegistryAsOfUtc</c> мав
/// унеможливити (<c>D-158</c>). Другу половину ланцюжка — що оркестратор вантажить
/// знімок саме на цей момент — доводить <c>Hse301GoldenTests.Прогін_читає_знімок_один_раз_на_момент_прогону</c>.
///
/// ⚠ На реальному SQL: момент порівнюється зі збереженим у <c>calc.CalculationRun</c>
/// (<c>datetime2(3)</c>), а не з годинником тесту.
///
/// Мутація: передавати в оркестратор <c>null</c> замість <c>run.RegistryAsOfUtc</c> —
/// тест червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class RecalculationJobRegistryAsOfTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Методології_рахуються_на_момент_знімка_прогону()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        var request = new RecalculationRequest(
            ProjectId: document.ProjectId,
            DocumentId: document.DocumentId,
            PeriodKey: document.PeriodKey.Value,
            TriggeredByUserId: null);

        var started = new DateTime(2026, 2, 3, 10, 15, 30, 123, DateTimeKind.Utc);
        var runner = new RecordingRunner();

        await using (var db = builder.CreateContext())
        {
            var job = new RecalculationJob(db, runner, RunHandler(), Formulas(), new TestClock(started));
            await job.ExecuteAsync(request, NoOpProgress.Instance, CancellationToken.None);
        }

        await using var verify = builder.CreateContext();
        var stored = await verify.CalculationRuns
            .AsNoTracking()
            .Where(r => r.ProjectId == document.ProjectId)
            .Select(r => r.RegistryAsOfUtc)
            .SingleAsync();

        Assert.Equal(started, stored);

        // Оркестратор викликано на названий період — і щоразу з моментом прогону.
        Assert.NotEmpty(runner.Moments);
        Assert.All(runner.Moments, moment => Assert.Equal(stored, moment));
    }

    /// <summary>
    /// X3-03 / D1-03: прогін, що стартує під час відкритого запису даних довідника, бере <c>startedAt</c>
    /// (а з ним і момент знімка <c>RegistryAsOfUtc</c>) лише ПІСЛЯ коміту цього запису.
    /// </summary>
    /// <remarks>
    /// Писач імітує <c>UnitOfWork.ApplyRegistryRevisionBumpsAsync</c>: перший оператор його транзакції —
    /// <c>UPDATE cfg.RegistryDef … DataRevision + 1</c> (X-лок рядка). До виправлення задача брала
    /// <c>startedAt</c> одразу й не чекала: знімок AS OF startedAt не бачив запису, що комітився пізніше, а
    /// його <c>DataChangedAt &lt; StartedAt</c> гасив позначку «застаріло».
    /// <para>
    /// ⚠ Детерміновано, без «почекати N секунд»: коміт відбувається лише тоді, коли сеанс задачі ВИДНО
    /// заблокованим писачем (<c>sys.dm_exec_requests.blocking_session_id</c>). Задача, що завершилась раніше,
    /// ніж її побачили заблокованою, — це і є дефект.
    /// </para>
    /// <para>
    /// Мутація: прибрати <c>AwaitRegistryWritersAsync</c> з задачі → задача завершується, не чекаючи писача,
    /// червоний.
    /// </para>
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "X3-03")]
    public async Task Прогін_що_стартує_під_час_відкритого_запису_довідника_чекає_його_коміту()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        // Z5-01: задача чекає лише довідники, які читають методології, — тут він такий.
        var registryId = await CreateRegistryAsync(builder, "X303", readByMethodology: true);

        await using var writer = new SqlConnection(sql.ConnectionString);
        await writer.OpenAsync();
        var writerSession = await SessionIdAsync(writer);
        var transaction = await BeginRegistryWriteAsync(writer, registryId);

        var clock = new CommitProbeClock(new DateTime(2026, 2, 3, 10, 15, 30, DateTimeKind.Utc));
        var request = new RecalculationRequest(
            ProjectId: document.ProjectId,
            DocumentId: document.DocumentId,
            PeriodKey: document.PeriodKey.Value,
            TriggeredByUserId: null);

        await using var db = builder.CreateContext();
        var job = new RecalculationJob(db, new RecordingRunner(), RunHandler(), Formulas(), clock);
        var run = Task.Run(() => job.ExecuteAsync(request, NoOpProgress.Instance, CancellationToken.None));

        try
        {
            var blocked = await WaitBlockedByAsync(writerSession, run, TimeSpan.FromSeconds(60));
            Assert.True(blocked, "Задача перерахунку не чекала на відкритий запис довідника (X3-03).");

            clock.Committed = true;
            await transaction.CommitAsync();
        }
        finally
        {
            if (!clock.Committed)
            {
                await transaction.RollbackAsync();
            }

            await transaction.DisposeAsync();
        }

        await run;

        Assert.NotEmpty(clock.Reads);
        Assert.All(clock.Reads, committed => Assert.True(committed));
    }

    /// <summary>
    /// Z5-01: відкритий запис довідника, якого НЕ читає жодна методологія, перерахунок не тримає.
    /// </summary>
    /// <remarks>
    /// До виправлення задача читала <c>MAX(DataRevision)</c> з УСІЄЇ <c>cfg.RegistryDef</c> під
    /// <c>READCOMMITTEDLOCK</c>: скан чекав на X-лок будь-якого рядка до <c>CommandTimeout</c>, тож тут вона
    /// падала б <c>SqlException</c> таймауту, а не завершувалась. Такий запис позначки «застаріло» не гасить
    /// (<c>StaleResultsQuery</c> бере лише ребра <c>SourceKind = 1</c>), чекати його нема чого.
    /// <para>
    /// Друга половина: з'єднання контексту, відкрите ДО задачі, після неї лишається без ліміту очікування
    /// (<c>@@LOCK_TIMEOUT = -1</c>) — <c>SET LOCK_TIMEOUT</c> задачі не протікає в її подальші оператори.
    /// </para>
    /// <para>
    /// Мутації: прибрати фільтр за <c>RegistryUse</c> (скан усієї таблиці) → червоний (таймаут);
    /// прибрати скидання <c>SET LOCK_TIMEOUT -1</c> → червоний (5000 замість -1).
    /// </para>
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "Z5-01")]
    public async Task Запис_довідника_без_методологій_не_тримає_перерахунок()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var registryId = await CreateRegistryAsync(builder, "Z501U", readByMethodology: false);

        await using var writer = new SqlConnection(sql.ConnectionString);
        await writer.OpenAsync();
        var transaction = await BeginRegistryWriteAsync(writer, registryId);

        try
        {
            await using var db = builder.CreateContext();
            await db.Database.OpenConnectionAsync();

            var job = new RecalculationJob(
                db, new RecordingRunner(), RunHandler(), Formulas(), new TestClock(DateTime.UtcNow));
            await job.ExecuteAsync(Request(document), NoOpProgress.Instance, CancellationToken.None);

            var lockTimeout = await db.Database
                .SqlQuery<int>($"SELECT @@LOCK_TIMEOUT AS Value")
                .OrderBy(v => v)
                .Take(1)
                .ToListAsync();
            Assert.Equal(-1, Assert.Single(lockTimeout));
        }
        finally
        {
            await transaction.RollbackAsync();
            await transaction.DisposeAsync();
        }
    }

    /// <summary>
    /// Z5-01: запис довідника, який читає методологія, що не комітиться довше за
    /// <see cref="RecalculationJob.RegistryWriterWaitMs"/>, — задача ВІДКЛАДАЄТЬСЯ (звільняє місце лейна й
    /// applock документа), а не висить до <c>CommandTimeout</c> і не стартує прогін.
    /// </summary>
    /// <remarks>
    /// До виправлення межі очікування не було: задача висіла 60 с (<c>CommandTimeout</c>) і падала
    /// <c>SqlException</c> таймауту, який <c>JobRetryPolicy</c> повторює, — тут червоний за типом винятку.
    /// Годинник задачі не читався жодного разу: прогону (<c>startedAt</c>) на знімку без цього запису немає.
    /// <para>Мутація: прибрати <c>SET LOCK_TIMEOUT</c> → червоний.</para>
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "Z5-01")]
    public async Task Довгий_запис_довідника_методології_відкладає_перерахунок(bool methodology)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var registryId = await CreateRegistryAsync(builder, "Z501M", readByMethodology: methodology);
        if (!methodology)
        {
            // fx-registry-use-complete: a formula of a template reads it.
            await using var setup = builder.CreateContext();
            setup.RegistryUses.Add(RegistryUse.ForTemplateFormula(int.MaxValue, registryId, fieldPath: null));
            await setup.SaveChangesAsync();
        }

        await using (var check = builder.CreateContext())
        {
            // One reader in both cases: a methodology, or a formula of a template and no methodology.
            var reader = Assert.Single(await check.RegistryUses.AsNoTracking().Where(u => u.RegistryDefId == registryId).ToListAsync());
            Assert.Equal(methodology, reader.SourceKind == 1);
        }

        await using var writer = new SqlConnection(sql.ConnectionString);
        await writer.OpenAsync();
        var transaction = await BeginRegistryWriteAsync(writer, registryId);

        var clock = new CommitProbeClock(new DateTime(2026, 2, 3, 10, 15, 30, DateTimeKind.Utc));
        try
        {
            await using var db = builder.CreateContext();
            var job = new RecalculationJob(db, new RecordingRunner(), RunHandler(), Formulas(), clock);

            var deferred = await Assert.ThrowsAsync<JobDeferredException>(
                () => job.ExecuteAsync(Request(document), NoOpProgress.Instance, CancellationToken.None));

            Assert.Equal(RecalculationJob.RegistryWriterResource, deferred.Resource);
            Assert.Equal(RecalculationDocumentLock.DeferDelay, deferred.Delay);
            Assert.Empty(clock.Reads);
        }
        finally
        {
            await transaction.RollbackAsync();
            await transaction.DisposeAsync();
        }
    }

    /// <summary>
    /// fx-mark-order N-2: an import saves two registries in one transaction, a publication also writes which registries it reads. The run waits
    /// for the first of them and holds nothing meanwhile, so the save gets the second at once, in either order, and there is no deadlock.
    /// </summary>
    /// <param name="ascending">The save takes the registry with the smaller number first.</param>
    /// <param name="publication">The save also writes a use of the registry.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-mark-order")]
    public async Task Save_of_two_registries_and_a_waiting_run_do_not_block_each_other(bool ascending, bool publication)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        int[] registries =
        [
            await CreateRegistryAsync(builder, "N2A", readByMethodology: true),
            await CreateRegistryAsync(builder, "N2B", readByMethodology: true),
        ];
        var (first, second) = ascending ? (registries[0], registries[1]) : (registries[1], registries[0]);

        await using var writer = new SqlConnection(sql.ConnectionString);
        await writer.OpenAsync();
        var session = await SessionIdAsync(writer);
        await using var transaction = await BeginRegistryWriteAsync(writer, first);
        if (publication)
        {
            await using var use = writer.CreateCommand();
            use.Transaction = transaction;
            use.CommandText = """
                INSERT cfg.RegistryUse (SourceKind, SourceId, FormulaCode, RegistryDefId, FieldPath)
                SELECT SourceKind, SourceId, N'F2', @id, FieldPath FROM cfg.RegistryUse WHERE RegistryDefId = @id;
                """;
            use.Parameters.AddWithValue("@id", second);
            Assert.Equal(1, await use.ExecuteNonQueryAsync());
        }

        await using var db = builder.CreateContext();
        var job = new RecalculationJob(db, new RecordingRunner(), RunHandler(), Formulas(), new TestClock(DateTime.UtcNow));
        var run = Task.Run(() => job.ExecuteAsync(Request(document), NoOpProgress.Instance, CancellationToken.None));
        Assert.True(await WaitBlockedByAsync(session, run, TimeSpan.FromSeconds(60)), "The run did not wait for the save.");

        await using (var bump = writer.CreateCommand())
        {
            bump.Transaction = transaction;
            bump.CommandText = "SET LOCK_TIMEOUT 0; UPDATE cfg.RegistryDef SET DataRevision = DataRevision + 1 WHERE Id = @id;";
            bump.Parameters.AddWithValue("@id", second);
            Assert.Equal(1, await bump.ExecuteNonQueryAsync());
        }

        Assert.False(run.IsCompleted);
        await transaction.CommitAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>
    /// I21: three registries are being saved when the run comes, and the saves end one after another. Each has its own time to end, so the run waits
    /// for one after the other, is not put off, and takes its moment after the last of them.
    /// </summary>
    /// <remarks>Mutation: take <c>AwaitRegistryWritersAsync</c> out of the job, or ask only for the first registry - the run ends too early, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-mark-order")]
    public async Task A_run_waits_for_three_registries_one_after_another_and_begins_after_the_last()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var saves = new Dictionary<int, (SqlConnection Connection, SqlTransaction Transaction)>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var registry = await CreateRegistryAsync(builder, "I21", readByMethodology: true);
                var writer = new SqlConnection(sql.ConnectionString);
                await writer.OpenAsync();
                saves.Add(await SessionIdAsync(writer), (writer, await BeginRegistryWriteAsync(writer, registry)));
            }

            var clock = new CommitProbeClock(DateTime.UtcNow);
            await using var db = builder.CreateContext();
            var job = new RecalculationJob(db, new RecordingRunner(), RunHandler(), Formulas(), clock);
            var run = Task.Run(() => job.ExecuteAsync(Request(document), NoOpProgress.Instance, CancellationToken.None));

            // Whichever registry is asked first: the save that holds the run is the one that ends.
            var open = saves.Keys.ToList();
            while (open.Count > 0)
            {
                var holds = await BlockerAsync(open, run, TimeSpan.FromSeconds(60));
                Assert.True(holds is not null, $"The run did not wait for {open.Count} of three saves.");
                open.Remove(holds.Value);
                clock.Committed = open.Count == 0;
                await saves[holds.Value].Transaction.CommitAsync();
            }

            await run.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.NotEmpty(clock.Reads);
            Assert.All(clock.Reads, committed => Assert.True(committed));
        }
        finally
        {
            foreach (var (connection, transaction) in saves.Values)
            {
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
            }
        }
    }

    /// <summary>The first of the sessions that somebody waits for; <c>null</c> - the job ended, or the time is over.</summary>
    private async Task<int?> BlockerAsync(IReadOnlyCollection<int> sessions, Task job, TimeSpan timeout)
    {
        await using var probe = new SqlConnection(sql.ConnectionString);
        await probe.OpenAsync();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !job.IsCompleted)
        {
            await using var command = probe.CreateCommand();
            command.CommandText = "SELECT DISTINCT CAST(blocking_session_id AS int) FROM sys.dm_exec_requests WHERE blocking_session_id > 0;";
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    if (sessions.Contains(reader.GetInt32(0)))
                    {
                        return reader.GetInt32(0);
                    }
                }
            }

            await Task.Delay(50);
        }

        return null;
    }

    private static RecalculationRequest Request(TestDocument document)
        => new(
            ProjectId: document.ProjectId,
            DocumentId: document.DocumentId,
            PeriodKey: document.PeriodKey.Value,
            TriggeredByUserId: null);

    /// <summary>Новий довідник; <paramref name="readByMethodology"/> — з ребром «формула версії методології».</summary>
    /// <remarks>
    /// ⚠ Версія методології — <see cref="int.MaxValue"/>: зовнішнього ключа на <c>SourceId</c> немає
    /// (<c>RegistryUse</c>), а справжньої версії з таким Id не буває — ребро не потрапить у чужі вибірки
    /// «застаріло» чи «Де використано».
    /// </remarks>
    private static async Task<int> CreateRegistryAsync(TestDocumentBuilder builder, string prefix, bool readByMethodology)
    {
        await using var setup = builder.CreateContext();
        var registry = new RegistryDef(
            EcrCode.Create($"{prefix}_{Guid.NewGuid():N}"[..20]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = prefix }),
            isTemporal: false);
        setup.RegistryDefs.Add(registry);
        await setup.SaveChangesAsync();

        if (readByMethodology)
        {
            setup.RegistryUses.Add(RegistryUse.ForMethodologyFormula(int.MaxValue, "F1", registry.Id, fieldPath: null));
            await setup.SaveChangesAsync();
        }

        return registry.Id;
    }

    private static async Task<int> SessionIdAsync(SqlConnection connection)
    {
        await using var spid = connection.CreateCommand();
        spid.CommandText = "SELECT CAST(@@SPID AS int);";
        return (int)(await spid.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Відкрита транзакція запису даних довідника: перший оператор — як
    /// <c>UnitOfWork.ApplyRegistryRevisionBumpsAsync</c> (X-лок рядка <c>cfg.RegistryDef</c>).
    /// </summary>
    private static async Task<SqlTransaction> BeginRegistryWriteAsync(SqlConnection writer, int registryId)
    {
        var transaction = (SqlTransaction)await writer.BeginTransactionAsync();
        await using var bump = writer.CreateCommand();
        bump.Transaction = transaction;
        bump.CommandText = "UPDATE cfg.RegistryDef SET DataRevision = DataRevision + 1 WHERE Id = @id;";
        bump.Parameters.AddWithValue("@id", registryId);
        Assert.Equal(1, await bump.ExecuteNonQueryAsync());
        return transaction;
    }

    /// <summary>Чекає, поки якийсь сеанс стане заблокованим <paramref name="blockerSession"/>.</summary>
    /// <returns><c>false</c> — задача завершилась (чи вийшов час), так і не чекавши.</returns>
    private async Task<bool> WaitBlockedByAsync(int blockerSession, Task job, TimeSpan timeout)
    {
        await using var probe = new SqlConnection(sql.ConnectionString);
        await probe.OpenAsync();

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !job.IsCompleted)
        {
            await using var command = probe.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @blocker;";
            command.Parameters.AddWithValue("@blocker", blockerSession);
            if ((int)(await command.ExecuteScalarAsync())! > 0)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }

    /// <summary>Годинник, що запам'ятовує, чи писач уже закомітився на момент кожного читання.</summary>
    private sealed class CommitProbeClock(DateTime utcNow) : Ecr.Domain.Abstractions.IClock
    {
        private volatile bool _committed;

        public bool Committed
        {
            get => _committed;
            set => _committed = value;
        }

        public System.Collections.Concurrent.ConcurrentQueue<bool> Reads { get; } = new();

        public DateTime UtcNow
        {
            get
            {
                Reads.Enqueue(_committed);
                return utcNow;
            }
        }
    }

    /// <summary>Служба перерахунку формул шаблону над підставними портами.</summary>
    private static Ecr.Application.Recalculation.RecalculationService Formulas()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<string, ExpressionValue>());

        return new(
            Substitute.For<ICellStore>(),
            Substitute.For<IRowStore>(),
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            new TestClock(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Substitute.For<IUnitOfWork>(),
            Substitute.For<ISheetEditGate>());
    }

    private static RunCalculationHandler RunHandler()
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            Substitute.For<ICalculationResultStore>(),
            Substitute.For<IBackgroundJobScheduler>(),
            Substitute.For<IUnitOfWork>(),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            new TestClock(DateTime.UtcNow));

    /// <summary>Оркестратор, що запам'ятовує момент знімка кожного виклику.</summary>
    /// <remarks>
    /// ⚠ Перевантаження без моменту записує окреме значення-маркер: якщо задача
    /// кличе саме його, момент загублено, і тест мусить це побачити.
    /// </remarks>
    private sealed class RecordingRunner : ICalculationRunner
    {
        private static readonly DateTime NoMoment = DateTime.MinValue;

        public List<DateTime?> Moments { get; } = [];

        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            Moments.Add(NoMoment);
            return Task.FromResult(new ModuleProfile());
        }

        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress,
            DateTime? registryAsOfUtc, CancellationToken ct)
        {
            Moments.Add(registryAsOfUtc);
            return Task.FromResult(new ModuleProfile());
        }
    }

    /// <summary>Канал прогресу, що нічого не робить.</summary>
    private sealed class NoOpProgress : IJobProgress
    {
        public static readonly NoOpProgress Instance = new();

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
