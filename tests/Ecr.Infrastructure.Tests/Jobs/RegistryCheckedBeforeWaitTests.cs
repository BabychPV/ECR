// tests/Ecr.Infrastructure.Tests/Jobs/RegistryCheckedBeforeWaitTests.cs
using System.Data.Common;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-mark-order N-2: before a run takes its start it waits for the open changes of the registries it reads, one registry after another.
/// While it waits for the second, the first can be changed. The run must have the new entry, or the month must be out of date.
/// </summary>
/// <remarks>
/// The job, the stores, the change of the registry and the locks are real; the methodology only counts the entries of both registries as
/// they were at the moment of the run. Which registry the run looks at first is asked of the server, not assumed: both are held, and the
/// one the run waits for is the first.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-mark-order")]
public sealed class RegistryCheckedBeforeWaitTests(SqlServerFixture sql)
{
    private static readonly SystemClock Clock = new();
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Less than the 5 seconds the run waits for one registry.</summary>
    private static readonly TimeSpan WriterPatience = TimeSpan.FromSeconds(4);

    private sealed record Month(TestDocumentBuilder Builder, TestDocument Document, int VersionId, int UnitId, int[] Registries);

    /// <summary>The change of the first registry has its moment before the start of the run and is committed after its end.</summary>
    [Fact]
    public async Task Registry_changed_while_the_run_waits_for_another_leaves_a_mark_or_the_new_number()
    {
        var (number, marked) = await ChangeFirstWhileTheRunWaitsForSecondAsync(committedBeforeTheStart: false);

        Assert.True(
            marked || number == 3m,
            $"An entry was added to a registry, the result still counts {number:0} entries instead of 3 and nothing says it is out of date: "
            + "the month can be submitted and approved with numbers of the old registry.");
    }

    /// <summary>The control: the same change, committed while the run still waits for the second registry.</summary>
    [Fact]
    public async Task Registry_change_committed_before_the_start_is_in_the_number()
    {
        var (number, marked) = await ChangeFirstWhileTheRunWaitsForSecondAsync(committedBeforeTheStart: true);

        Assert.Equal((3m, false), (number, marked));
    }

    private async Task<(decimal Number, bool Marked)> ChangeFirstWhileTheRunWaitsForSecondAsync(bool committedBeforeTheStart)
    {
        var month = await MonthAsync();

        // The month as people know it: one entry in each registry, calculated, not marked.
        foreach (var id in month.Registries)
        {
            await using var seed = await RegistryChange.PrepareAsync(sql, id, "E1");
            seed.LetCommit();
            await seed.SaveAsync();
        }

        LetTheClockPass();
        await RunJobAsync(month);
        Assert.Equal((2m, false), await SeenAsync(month));

        await using var holdA = await RegistryHold.TakeAsync(sql.ConnectionString, month.Registries[0]);
        await using var holdB = await RegistryHold.TakeAsync(sql.ConnectionString, month.Registries[1]);
        var run = Task.Run(() => RunJobAsync(month));

        var first = await WaitedForAsync(run, holdA, holdB);
        var second = first == holdA ? holdB : holdA;
        await using var change = await RegistryChange.PrepareAsync(sql, first.RegistryId, "E2");

        // The run gets the first registry and stands before the second.
        await first.ReleaseAsync();
        Assert.Equal(second, await WaitedForAsync(run, second));

        // The first is changed now: its row is free again, and the change stands right before its commit, its moment already taken.
        var saving = Task.Run(change.SaveAsync);
        try
        {
            await Task.WhenAny(change.BeforeCommit, saving, Task.Delay(WriterPatience));
            Assert.True(
                change.BeforeCommit.IsCompleted,
                $"The change of the first registry did not come to its commit while the run waited for the second ({saving.Status}): "
                + "the run keeps what it has checked, and the case does not happen.");
            if (committedBeforeTheStart)
            {
                change.LetCommit();
                await saving;
            }

            LetTheClockPass();
            await second.ReleaseAsync();
            await run.WaitAsync(Patience);
            Assert.Equal(committedBeforeTheStart, saving.IsCompleted);
        }
        finally
        {
            // Nothing is left running when the test has failed on the way.
            change.LetCommit();
            await second.ReleaseAsync();
            await Task.WhenAny(Task.WhenAll(run, saving), Task.Delay(Patience));
        }

        await saving;
        return await SeenAsync(month);
    }

    /// <summary>Moments are stored in milliseconds: the next one is certainly later than the last.</summary>
    private static void LetTheClockPass()
    {
        var from = DateTime.UtcNow;
        Assert.True(SpinWait.SpinUntil(() => DateTime.UtcNow - from > TimeSpan.FromMilliseconds(20), Patience));
    }

    /// <summary>The hold that the run waits for.</summary>
    private async Task<RegistryHold> WaitedForAsync(Task run, params RegistryHold[] holds)
    {
        await using var probe = new SqlConnection(sql.ConnectionString);
        await probe.OpenAsync();
        for (var deadline = DateTime.UtcNow + Patience; ; await Task.Delay(10))
        {
            foreach (var hold in holds)
            {
                await using var command = probe.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @blocker;";
                command.Parameters.AddWithValue("@blocker", hold.SessionId);
                if ((int)(await command.ExecuteScalarAsync())! > 0)
                {
                    return hold;
                }
            }

            if (run.IsCompleted)
            {
                await run;
                Assert.Fail("The run ended without waiting for the open change of a registry.");
            }

            Assert.True(DateTime.UtcNow < deadline, "The run did not come to the registries.");
        }
    }

    /// <summary>A document with a bound methodology that reads two registries.</summary>
    private async Task<Month> MonthAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = sql.CreateContext();

        var methodology = new Methodology(EcrCode.Create($"RW_{tag}"), Name("Counts entries"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Clock.UtcNow);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE calc.MethodologyVersion
               SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1, EffectiveFrom = '20260101', ChangeReason = N'test'
             WHERE Id = {version.Id};
            """);
        db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, document.ColumnDefIds[1], methodology.Id, "tons", "{}"));

        RegistryDef[] registries =
        [
            new(EcrCode.Create($"RWA{tag}"), Name("Registry A"), isTemporal: false),
            new(EcrCode.Create($"RWB{tag}"), Name("Registry B"), isTemporal: false),
        ];
        db.RegistryDefs.AddRange(registries);
        await db.SaveChangesAsync();
        db.RegistryUses.AddRange(registries.Select(r => RegistryUse.ForMethodologyFormula(version.Id, "F1", r.Id, "X")));
        await db.SaveChangesAsync();

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        return new Month(builder, document, version.Id, unitId, [.. registries.Select(r => r.Id)]);
    }

    /// <summary>One recalculation of the month by the real job.</summary>
    private async Task RunJobAsync(Month month)
    {
        await using var db = sql.CreateContext();
        var runs = new RunCalculationHandler(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, Clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            Clock);
        var job = new RecalculationJob(db, new CountingRunner(sql, month), runs, NoFormulas(), Clock);
        await job.ExecuteAsync(
            new RecalculationRequest(
                month.Document.ProjectId, month.Document.DocumentId, month.Document.PeriodKey.Value, TriggeredByUserId: 1),
            new SilentProgress(),
            CancellationToken.None);
    }

    /// <summary>The number of the current run and whether the month is out of date; the card, the list and the panel must agree.</summary>
    private async Task<(decimal Number, bool Marked)> SeenAsync(Month month)
    {
        var (documentId, period) = (month.Document.DocumentId, month.Document.PeriodKey.Value);
        await using var db = sql.CreateContext();
        var runId = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == documentId && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.Id)
            .SingleAsync();
        var number = await db.CalculationResults.AsNoTracking()
            .Where(r => r.CalculationRunId == runId && r.DocumentId == documentId)
            .Select(r => r.Value)
            .SingleAsync();

        var card = await new DocumentStore(db).FindAsync(documentId, new PeriodKeyFilter(period), CancellationToken.None);
        Assert.NotNull(card);
        var marked = card.ResultsStale == true;
        Assert.Equal(marked, await StaleResultsQuery.Documents(db, period).AnyAsync(r => r.DocumentId == documentId));
        Assert.Equal(
            marked,
            (await new MethodologyStore(db).GetCalculationFreshnessAsync(documentId, period, null, CancellationToken.None)).IsStale);
        return (number, marked);
    }

    /// <summary>The template has no formulas: only the methodology gives a number.</summary>
    private static RecalculationService NoFormulas()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new RecalculationService(
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            Clock,
            Substitute.For<IUnitOfWork>(),
            Substitute.For<ISheetEditGate>());
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>The methodology: how many entries both registries had at the moment of the run.</summary>
    private sealed class CountingRunner(SqlServerFixture sql, Month month) : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => throw new InvalidOperationException("The run lost the moment at which it reads the registries.");

        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, DateTime? registryAsOfUtc, CancellationToken ct)
        {
            if (bindings.Count == 0)
            {
                return new ModuleProfile();
            }

            var moment = registryAsOfUtc ?? throw new InvalidOperationException("The run has no moment at which it reads the registries.");
            await using var db = sql.CreateContext();
            var entries = await db.RegistryEntries.TemporalAsOf(moment).AsNoTracking()
                .CountAsync(e => month.Registries.Contains(e.RegistryDefId), ct);
            await new CalculationResultStore(db, Clock).WriteResultsAsync(
                calculationRunId,
                [new CalculationOutput(
                    documentId, "R-1", [new CalculationOutputValue(month.VersionId, null, "tons", entries, month.UnitId)], [])],
                ct);
            await db.SaveChangesAsync(ct);
            return new ModuleProfile();
        }
    }

    private sealed class SilentProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Holds the row of a registry as an open change does, and changes nothing.</summary>
    private sealed class RegistryHold : IAsyncDisposable
    {
        private readonly SqlConnection _connection;
        private readonly SqlTransaction _transaction;
        private bool _released;

        private RegistryHold(SqlConnection connection, SqlTransaction transaction, int registryId, int sessionId)
            => (_connection, _transaction, RegistryId, SessionId) = (connection, transaction, registryId, sessionId);

        public int RegistryId { get; }

        public int SessionId { get; }

        public static async Task<RegistryHold> TakeAsync(string connectionString, int registryId)
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                "UPDATE cfg.RegistryDef SET DataRevision = DataRevision WHERE Id = @id; SELECT CAST(@@SPID AS int);";
            command.Parameters.AddWithValue("@id", registryId);
            return new RegistryHold(connection, transaction, registryId, (int)(await command.ExecuteScalarAsync())!);
        }

        public async Task ReleaseAsync()
        {
            if (!_released)
            {
                _released = true;
                await _transaction.RollbackAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await ReleaseAsync();
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    /// <summary>A new entry of a registry, saved as the program does it; stands between the moment of the change and its commit.</summary>
    private sealed class RegistryChange : DbTransactionInterceptor, IAsyncDisposable
    {
        private readonly TaskCompletionSource _beforeCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly EcrDbContext _db;
        private RegistryDef? _registry;

        private RegistryChange(SqlServerFixture sql) => _db = sql.CreateContext(this);

        public Task BeforeCommit => _beforeCommit.Task;

        public static async Task<RegistryChange> PrepareAsync(SqlServerFixture sql, int registryId, string code)
        {
            var change = new RegistryChange(sql);
            change._registry = await change._db.RegistryDefs.SingleAsync(d => d.Id == registryId);
            change._db.RegistryEntries.Add(new RegistryEntry(registryId, EcrCode.Create(code), Name(code), 1, Clock.UtcNow));
            return change;
        }

        public Task SaveAsync()
        {
            var work = new UnitOfWork(_db, Clock);
            return work.ExecuteInTransactionAsync(
                async token =>
                {
                    _registry!.BumpDataRevision();
                    await work.SaveChangesAsync(token);
                },
                CancellationToken.None);
        }

        public void LetCommit() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            _beforeCommit.TrySetResult();
            await _released.Task.WaitAsync(TimeSpan.FromMinutes(3), cancellationToken);
            return result;
        }

        public ValueTask DisposeAsync() => _db.DisposeAsync();
    }
}
