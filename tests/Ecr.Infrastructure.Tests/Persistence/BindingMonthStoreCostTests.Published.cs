// tests/Ecr.Infrastructure.Tests/Persistence/BindingMonthStoreCostTests.Published.cs
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F46: what the marks cost when they are written with the change: the publication of a version for one document and for 1,000 with twelve
/// calculated months each, the change of the header of one of them, and the last failure of its year.
/// </summary>
public sealed partial class BindingMonthStoreCostTests
{
    private const int MonthsOfYear = 12;

    [Fact]
    [Trait("Requirement", "sweep-A-1")]
    [Trait("Requirement", "sweep-A-3")]
    [Trait("Requirement", "sweep-A-4")]
    public async Task Marks_of_a_publication_and_of_a_header_change_have_a_known_price()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        for (var month = 1; month <= MonthsOfYear; month++)
        {
            await builder.AddPeriodAsync(chain, new PeriodKey((chain.PeriodKey.Value / 100 * 100) + month));
        }

        int methodologyId;
        await using (var db = builder.CreateContext())
        {
            methodologyId = (await ReaderMonthMarksTests.AddMethodologyAsync(db)).MethodologyId;
            db.CalculationBindings.Add(new CalculationBinding(chain.TableDefId, chain.ColumnDefIds[^1], methodologyId, "OUT", "{}"));
            await db.SaveChangesAsync();
        }

        try
        {
            await OtherYearsPortionAsync(chain, 1);
            await NameTemplatesAsync();
            await PricesAsync(chain, methodologyId, documents: 1); // The first time the plans are made, and that reads pages too.
            var one = await PricesAsync(chain, methodologyId, documents: 1);
            var headerOfOne = await HeaderTablesAsync(chain);
            await WhoWaitsForThePublicationAsync(chain, documents: 1);
            for (var portion = 0; portion < 9; portion++)
            {
                await OtherYearsPortionAsync(chain, 100);
            }

            await OtherYearsPortionAsync(chain, 99);
            await NameTemplatesAsync();
            await PricesAsync(chain, methodologyId, documents: 1_000); // As above: after 12,000 new months the statistics are made again, once.
            var thousand = await PricesAsync(chain, methodologyId, documents: 1_000);
            var headerOfThousand = await HeaderTablesAsync(chain);
            await WhoWaitsForThePublicationAsync(chain, documents: 1_000);

            foreach (var (name, price) in one)
            {
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{name}: 1 document {price.Commands} commands, {price.Pages} pages; 1,000 documents {thousand[name].Commands} commands, {thousand[name].Pages} pages"));
            }

            // Only the marks grow with the months, by portions: one statement for 12 months, twelve for 12,000.
            Assert.All(one.Where(p => p.Key != Marks), p => Assert.Equal(p.Value.Commands, thousand[p.Key].Commands));
            Assert.Equal((MonthsOfYear * 1_000 / OutOfDateMarks.PortionSize) - 1, thousand[Marks].Commands - one[Marks].Commands);

            // A header change, by table: the others cost it a deeper index and nothing more. In the whole number above a walk through the runs of each month
            // (78 pages more) would not be seen: about 1,100 pages of it are the plan, made at each change (RECOMPILE), a hundred more or less each time.
            output.WriteLine($"{Header}, tables: 1 document {Shown(headerOfOne)}; 1,000 documents {Shown(headerOfThousand)}");
            Assert.All(headerOfThousand, t => Assert.True(
                t.Value <= headerOfOne.GetValueOrDefault(t.Key) + DeeperBy(t.Key),
                $"{t.Key}: 1 document {headerOfOne.GetValueOrDefault(t.Key)} pages, 1,000 documents {t.Value}, {DeeperBy(t.Key)} more allowed"));

            // The last failure of a year looks for the runs of the document only: a walk through the 12,000 runs of the project is about 65 pages more.
            Assert.InRange(thousand[Failure].Pages, 1, one[Failure].Pages + (2 * MonthsOfYear));
        }
        finally
        {
            await RemoveYearsAsync(chain);
        }
    }

    private static string Shown(IReadOnlyDictionary<string, long> tables) => string.Join(", ", tables.Select(t => $"{t.Key} {t.Value}"));

    /// <summary>Pages that a header change may read more in a table when its index has one level more: one for each place it looks up in twelve months.</summary>
    private static long DeeperBy(string table) => table switch
    {
        "CalculationRun" => (4 * MonthsOfYear) + 1, // The document's run and that of the project, by the order of the journal and by the mark; the runs going on.
        "RowChange" => 5 * MonthsOfYear, // An entry in the table and one in its index, each with a level more and now and then a page that is split.
        "TableInstance" => 2 * MonthsOfYear, // The sheets of the document and the first table of each.
        _ => MonthsOfYear,
    };

    /// <summary>What the change of the header of the newest document reads, by table.</summary>
    private async Task<Dictionary<string, long>> HeaderTablesAsync(TestDocument chain)
    {
        long document;
        await using (var find = sql.CreateContext())
        {
            document = await find.Documents.Where(d => d.ProjectId == chain.ProjectId).MaxAsync(d => d.Id);
        }

        var year = chain.PeriodKey.Value / 100;
        var (_, reads) = await TablesAsync(db => new ReaderMonthMarks(
                db, new SystemClock(), Substitute.For<ITemplateLayoutRegistry>(), new ScriptRuntimeStore(db), null)
            .OnHeaderChangedAsync(
                document, chain.ProjectId, [.. Enumerable.Range((year * 100) + 1, MonthsOfYear)], CancellationToken.None));
        Assert.Contains(reads, r => r is { Table: "CalculationRun", Pages: > 0 });
        Assert.Contains(reads, r => r is { Table: "RowChange", Pages: > 0 });
        return reads.ToDictionary(r => r.Table, r => r.Pages);
    }

    private const string Marks = "publication: marks";
    private const string Header = "header change: sheets and marks";
    private const string Failure = "calc-status: last failure of the year";

    private async Task<Dictionary<string, (int Commands, long Pages)>> PricesAsync(TestDocument chain, int methodologyId, int documents)
    {
        var counter = new CommandCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>()
                .UseSqlServer(sql.ConnectionString, o => o.CommandTimeout(SetUpSeconds)).AddInterceptors(counter).Options);
        await db.Database.OpenConnectionAsync();
        var prices = new Dictionary<string, (int, long)>();
        var clock = new TestClock(new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc));
        var store = new BindingMonthStore(db, clock);
        var bindings = new CalculationBindingStore(db);

        var tables = await PriceAsync("publication: tables", () => bindings.ListReachedTablesAsync(methodologyId, CancellationToken.None));
        Assert.Equal([chain.TableDefId], tables);
        var months = await PriceAsync("publication: calculated months", () => store.ListCalculatedAsync(tables, CancellationToken.None));
        Assert.Equal(documents * MonthsOfYear, months.Count);
        await PriceAsync(Marks, async () =>
        {
            await store.MarkPublishedAsync(tables, months, CancellationToken.None);
            return true;
        });
        await PriceAsync(
            "publication: a run meanwhile", () => store.RunOverlapsAsync(tables, clock.UtcNow, alsoRunning: false, CancellationToken.None));
        await PriceAsync(
            "for comparison, today's list for the queue",
            () => bindings.ListBoundDocumentPeriodsAsync(methodologyId, new DateOnly(2000, 1, 1), null, CancellationToken.None));

        var document = months.Max(m => m.DocumentId);
        var year = chain.PeriodKey.Value / 100;
        var marks = new ReaderMonthMarks(db, clock, Substitute.For<ITemplateLayoutRegistry>(), new ScriptRuntimeStore(db), null);
        await PriceAsync(Header, async () =>
        {
            await marks.OnHeaderChangedAsync(
                document, chain.ProjectId, [.. Enumerable.Range((year * 100) + 1, MonthsOfYear)], CancellationToken.None);
            return true;
        });
        // The only one of these whose pages are judged: a question, so it is asked several times.
        var (failurePages, failureCommands) = await PagesOf.SmallestAsync(db, async () =>
        {
            counter.Count = 0;
            await new DocumentCalcStatusStore(db).LastFailuresOfYearAsync(document, chain.ProjectId, year, DateTime.UnixEpoch, CancellationToken.None);
            return counter.Count;
        });
        prices[Failure] = (failureCommands, failurePages);
        return prices;

        async Task<T> PriceAsync<T>(string name, Func<Task<T>> act)
        {
            var pages = await SessionPagesAsync(db);
            counter.Count = 0;
            var result = await act();
            var commands = counter.Count;
            prices[name] = (commands, await SessionPagesAsync(db) - pages);
            return result;
        }
    }

    /// <summary>
    /// The marks are written in the transaction of the publication, so its locks live until the commit: the new entries, and the lock of the
    /// journal of every document (<see cref="JournalOrder"/>). A person who saves takes the same shared lock and goes on; a run that starts
    /// meanwhile must not read yet, and is put off. A save of a registry that the version reads and a publication of a template wait for the
    /// locks that the publication took before the marks.
    /// </summary>
    private async Task WhoWaitsForThePublicationAsync(TestDocument chain, int documents)
    {
        await using var publication = sql.CreateContext();
        publication.Database.SetCommandTimeout(SetUpSeconds);
        var store = new BindingMonthStore(publication, new SystemClock());
        var months = await store.ListCalculatedAsync([chain.TableDefId], CancellationToken.None);
        Assert.Equal(documents * MonthsOfYear, months.Count);
        var document = months.Min(m => m.DocumentId); // The first portion: its lock is held the longest.
        await SaveAsync(chain, document); // The model and the plans are made.
        var alone = await SaveAsync(chain, document);
        var (runAlone, refused) = await RunMeanwhileAsync(chain, document);
        Assert.False(refused, "nobody holds the journal of the document");

        int registry;
        await using (var db = sql.CreateContext())
        {
            var read = new RegistryDef(
                EcrCode.Create($"WP{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Registry" }), isTemporal: false);
            db.RegistryDefs.Add(read);
            await db.SaveChangesAsync();
            registry = read.Id;
        }

        await using var transaction = await publication.Database.BeginTransactionAsync();
        await new PublicationOrder(publication).EnterMethodologyAsync(CancellationToken.None);
        await LockRegistryAsync(publication, registry);
        var watch = Stopwatch.StartNew();
        var registrySave = WaitAsync(db => LockRegistryAsync(db, registry));
        var templatePublication = WaitAsync(db => new PublicationOrder(db).EnterTemplateAsync(CancellationToken.None));
        var marks = Task.Run(() => store.MarkPublishedAsync([chain.TableDefId], months, CancellationToken.None));
        var (saves, longest) = (0, TimeSpan.Zero);
        while (!marks.IsCompleted)
        {
            var one = await SaveAsync(chain, document);
            (saves, longest) = (saves + 1, one > longest ? one : longest);
        }

        await marks;
        var written = watch.Elapsed;
        var beforeCommit = await SaveAsync(chain, document);
        var (runMeanwhile, putOff) = await RunMeanwhileAsync(chain, document);

        // The description of an application lock holds the first 32 characters of its name; the order of publications is a lock of its own.
        var locks = await publication.Database.SqlQueryRaw<string>("""
            SELECT CONCAT(o.name, ' ', l.resource_type, ' ', l.request_mode, ' x ', COUNT(*)) AS Value
              FROM sys.dm_tran_locks AS l
              LEFT JOIN sys.partitions AS p ON p.hobt_id = l.resource_associated_entity_id AND l.resource_type IN ('PAGE', 'KEY', 'RID', 'HOBT')
             CROSS APPLY (SELECT CASE WHEN l.resource_type = 'OBJECT' THEN OBJECT_NAME(l.resource_associated_entity_id)
                                      WHEN l.resource_type <> 'APPLICATION' THEN OBJECT_NAME(p.object_id)
                                      WHEN l.resource_description LIKE '%:[[]ecr:journal:%' THEN 'journal of a document'
                                      WHEN l.resource_description LIKE '%:[[]ecr.publication-order]%' THEN 'order of publications'
                                      ELSE l.resource_description END AS name) AS o
             WHERE l.request_session_id = @@SPID AND l.resource_database_id = DB_ID() AND l.resource_subtype = ''
               AND l.resource_type IN ('OBJECT', 'PAGE', 'KEY', 'RID', 'HOBT', 'APPLICATION')
             GROUP BY o.name, l.resource_type, l.request_mode
            """).ToListAsync();
        var commit = Stopwatch.StartNew();
        await transaction.CommitAsync();
        commit.Stop();
        var inAll = watch.Elapsed;
        var (registryWaited, templateWaited) = (await registrySave, await templatePublication);
        var (runAfter, stillPutOff) = await RunMeanwhileAsync(chain, document);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"who waits, {documents} documents, {months.Count} months: marks {written.TotalMilliseconds:0} ms, commit {commit.Elapsed.TotalMilliseconds:0} ms; a save alone {alone.TotalMilliseconds:0} ms, the longest of {saves} during the marks {longest.TotalMilliseconds:0} ms, before the commit {beforeCommit.TotalMilliseconds:0} ms; a run alone {runAlone.TotalMilliseconds:0} ms, before the commit put off: {putOff} after {runMeanwhile.TotalMilliseconds:0} ms (it comes again after {RecalculationDocumentLock.DeferDelay.TotalSeconds:0} s), after it {runAfter.TotalMilliseconds:0} ms; from the marks to the end of the commit with these questions {inAll.TotalMilliseconds:0} ms, a save of a registry waited {registryWaited}, a publication of a template {templateWaited}; locks: {string.Join(", ", locks)}"));
        Assert.True(putOff, "a run read while the publication was open");
        Assert.False(stillPutOff, "the publication is over");
        Assert.Contains($"journal of a document APPLICATION S x {documents}", locks);

        // syscolpars is where the server keeps the last number of an IDENTITY column. The INSERT into aud.RowChange writes it when the numbers it has
        // set aside are used up (on a new database with the first entries, then every 10,000), and the lock stays until the commit. It is IX on
        // the table alone: the insert of another person takes the same one and goes on.
        // What the publication took before the marks, once: its place among the publications and the registry its version reads.
        Assert.Contains("order of publications APPLICATION S x 1", locks);
        Assert.All(
            locks.Where(l => !l.Contains(" IS x ", StringComparison.Ordinal) && !l.Contains(" Sch-S x ", StringComparison.Ordinal)),
            l => Assert.Matches(
                "^((RowChange (OBJECT IX|PAGE IX|KEY X)|journal of a document APPLICATION S) x [0-9]+"
                + "|(order of publications APPLICATION S|RegistryDef (OBJECT IX|PAGE IU|KEY U)|syscolpars OBJECT IX) x 1)$",
                l));
    }

    /// <summary>The lock of a registry as its save and the publication of a reader take it (<c>RegistryStore.LockDefinitionIsStaleAsync</c>).</summary>
    private static Task<List<int>> LockRegistryAsync(EcrDbContext db, int registryDefId)
        => db.Database.SqlQuery<int>(
            $"SELECT DefinitionVersion AS Value FROM cfg.RegistryDef WITH (UPDLOCK, HOLDLOCK) WHERE Id = {registryDefId}").ToListAsync();

    /// <summary>How long another connection waits for a lock, or the refusal it gets.</summary>
    private async Task<string> WaitAsync(Func<EcrDbContext, Task> enter)
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var watch = Stopwatch.StartNew();
        var refused = string.Empty;
        try
        {
            await enter(db);
        }
        catch (Exception ex) when (ex is ConcurrencyConflictException or SqlException)
        {
            refused = $" and was refused ({ex.GetType().Name})";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{watch.Elapsed.TotalMilliseconds:0} ms{refused}");
    }

    /// <summary>Another connection marks the months of the document as the save of its header does; to wait for a lock 5 s is an error.</summary>
    private async Task<TimeSpan> SaveAsync(TestDocument chain, long documentId)
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 5000");
        var watch = Stopwatch.StartNew();
        await new ReaderMonthMarks(db, new SystemClock(), Substitute.For<ITemplateLayoutRegistry>(), new ScriptRuntimeStore(db), null)
            .OnHeaderChangedAsync(
                documentId, chain.ProjectId, [.. Enumerable.Range((chain.PeriodKey.Value / 100 * 100) + 1, MonthsOfYear)], CancellationToken.None);
        await transaction.CommitAsync();
        return watch.Elapsed;
    }

    /// <summary>A run of the document that starts now: how long it took, and whether it was put off.</summary>
    private async Task<(TimeSpan Took, bool PutOff)> RunMeanwhileAsync(TestDocument chain, long documentId)
    {
        await using var db = sql.CreateContext();
        var watch = Stopwatch.StartNew();
        try
        {
            await EmptyRunAsync(db, chain.ProjectId, documentId, chain.PeriodKey.Value);
            return (watch.Elapsed, false);
        }
        catch (JobDeferredException)
        {
            return (watch.Elapsed, true);
        }
    }

    private static Task<long> SessionPagesAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
