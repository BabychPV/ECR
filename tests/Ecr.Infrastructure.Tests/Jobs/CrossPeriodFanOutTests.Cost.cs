// tests/Ecr.Infrastructure.Tests/Jobs/CrossPeriodFanOutTests.Cost.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What it costs to find out on which versions the months of a year stand: it is asked with every change of a cell.</summary>
public sealed partial class CrossPeriodFanOutTests
{
    /// <summary>
    /// A year on one version and no formula over months: one command, the scale of versions, whether the project has none or one entry. A formula over months
    /// asks for the months that exist instead, and a year on two versions for both, unless the version of the change has such a formula itself. The first
    /// change of a process costs what the next ones do: nothing is kept.
    /// </summary>
    [Theory]
    [InlineData(0, 1, false, 1)]
    [InlineData(1, 1, false, 1)]
    [InlineData(1, 1, true, 1)]
    [InlineData(2, 2, false, 2)]
    [InlineData(2, 2, true, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task What_a_change_of_a_cell_asks_about_the_versions_of_its_year(int entries, int onVersions, bool overMonths, int asked)
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: overMonths ? (byte)5 : (byte)0, offset: overMonths ? (short)1 : (short)0, tableOfPeriod: _ => 0);
        ArrangeAllPeriodsHave(document, table.Id);
        if (onVersions > 1)
        {
            OtherVersion = await MoveMonthsAsync(builder, document, from: 2);
            _ = ArrangeOtherVersion(document, table.Id, kind: overMonths ? (byte)5 : (byte)0, offset: overMonths ? (short)1 : (short)0);
        }

        await using (var setup = builder.CreateContext())
        {
            var templateId = await setup.TemplateVersions.Where(v => v.Id == Version).Select(v => v.TemplateId).SingleAsync();
            if (entries == 1)
            {
                setup.ProjectTemplateVersions.Add(new ProjectTemplateVersion(document.ProjectId, templateId, 202601, Version));
            }

            await setup.SaveChangesAsync();
        }

        var commands = new ReadingCommands();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(commands).Options);
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db, null, _metadata);

        for (var change = 1; change <= 2; change++)
        {
            Assert.Equal(overMonths ? 1 : 0, await EnqueueAsync());
            Assert.Equal(asked * change, commands.Count);
        }

        Task<int> EnqueueAsync() => fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)], onlyEarlierReaders: false, hops: 1, CancellationToken.None);
    }

    /// <summary>F201: a job with changed numbers in 12 months asks once on which versions the year stands, as one with a single month; the next job asks again.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F201")]
    public async Task A_job_asks_once_on_which_versions_the_year_stands(int changedMonths)
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 0, offset: 0, tableOfPeriod: _ => 0);
        ArrangeAllPeriodsHave(document, table.Id);
        var commands = new ReadingCommands();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(commands).Options);
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db, null, _metadata);

        for (var job = 1; job <= 2; job++)
        {
            using var shared = new RecalculationSharedLoad(_rows, _versions);
            var ofRecalculation = new Dictionary<ValueTuple<long, int>, IReadOnlyList<int?>>();
            for (var month = 1; month <= changedMonths; month++)
            {
                Assert.Empty(await fanOut.FindReadersAsync(
                    document.DocumentId, new PeriodKey(202600 + month), [(table.Id, column.Id)], onlyEarlierReaders: false, hops: 1,
                    CancellationToken.None, shared: shared));

                // The job of a recalculation, which shares no other reading.
                Assert.Equal(0, await fanOut.EnqueueReadersAsync(
                    document.DocumentId, new PeriodKey(202600 + month), [(table.Id, column.Id)], onlyEarlierReaders: false, hops: 1,
                    CancellationToken.None, yearVersions: ofRecalculation));
            }

            Assert.Equal(job * 2, commands.Count);
        }
    }

    /// <summary>
    /// The jobs run in a process of their own. It has read the scale of versions, then another process moves the later months to a version that has a
    /// formula over months, and tells only itself. The next change of January is a change for February all the same.
    /// </summary>
    /// <remarks>Mutation: a scale kept in the memory of the process answers - no job, and the number of February stays old.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task A_move_made_by_another_process_is_seen_by_the_next_change()
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 0, offset: 0, tableOfPeriod: _ => 0);
        ArrangeAllPeriodsHave(document, table.Id);
        await using var ofJobs = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, ofJobs, null, _metadata);
        Assert.Equal(0, await EnqueueAsync());

        OtherVersion = await MoveMonthsAsync(builder, document, from: 2);
        _ = ArrangeOtherVersion(document, table.Id, kind: 3, offset: -1);

        Assert.Equal(1, await EnqueueAsync());

        Task<int> EnqueueAsync() => fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)], onlyEarlierReaders: false, hops: 1, CancellationToken.None);
    }

    /// <summary>The months of a document cost the same pages whether it is alone or among 400 documents of the same months.</summary>
    /// <remarks>Mutation: a range over the year instead of a seek for each month - the pages grow with the documents of the year.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task The_versions_of_the_months_cost_the_same_pages_among_400_documents()
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 5, offset: 1, tableOfPeriod: _ => 0);
        ArrangeAllPeriodsHave(document, table.Id);
        OtherVersion = await MoveMonthsAsync(builder, document, from: 2);
        _ = ArrangeOtherVersion(document, table.Id, kind: 5, offset: 1);

        var alone = await PagesAsync();
        var tag = Guid.NewGuid().ToString("N");
        await using var setup = builder.CreateContext();
        await setup.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT TOP (399) d.ProjectId, CONCAT({tag}, N'-', ROW_NUMBER() OVER (ORDER BY (SELECT 1))), d.NameL10n, d.CreatedAt, d.CreatedByUserId,
                   d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d CROSS JOIN sys.all_columns AS n
             WHERE d.Id = {document.DocumentId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT p.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, t.Id, d.CreatedAt, d.ModifiedAt
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             CROSS JOIN (SELECT TOP (20) Id FROM cfg.TableDef ORDER BY Id DESC) AS t
             WHERE d.BusinessKey LIKE {tag + "-%"};
            """);
        try
        {
            Assert.InRange(await PagesAsync(), 1, alone + 12);
        }
        finally
        {
            await setup.Database.ExecuteSqlAsync($"""
                DELETE i FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId WHERE d.BusinessKey LIKE {tag + "-%"};
                DELETE FROM doc.Document WHERE BusinessKey LIKE {tag + "-%"};
                """);
        }

        async Task<long> PagesAsync()
        {
            var recorded = new List<(string Text, List<(string Name, object? Value)> Parameters)>();
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(new Texts(recorded)).Options);
            await new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db, null, _metadata).EnqueueReadersAsync(
                document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)], onlyEarlierReaders: false, hops: 1, CancellationToken.None);
            var (text, parameters) = Assert.Single(recorded);

            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync();
            var messages = new List<string>();
            connection.InfoMessage += (_, args) => messages.Add(args.Message);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SET STATISTICS IO ON;\n{text}\nOPTION (RECOMPILE);\nSET STATISTICS IO OFF;";
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
            await command.ExecuteNonQueryAsync();
            return messages
                .SelectMany(m => Regex.Matches(m, @"Table 'TableInstance'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, TimeSpan.FromSeconds(5)))
                .Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        }
    }

    private sealed class Texts(List<(string Text, List<(string Name, object? Value)> Parameters)> recorded) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            recorded.Add((command.CommandText, [.. command.Parameters.Cast<DbParameter>().Select(p => (p.ParameterName, p.Value))]));
            return ValueTask.FromResult(result);
        }
    }
}
