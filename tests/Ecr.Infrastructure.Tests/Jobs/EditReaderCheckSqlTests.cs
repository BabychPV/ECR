// tests/Ecr.Infrastructure.Tests/Jobs/EditReaderCheckSqlTests.cs
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// "Does a methodology of this document read the edited column" after an edit in a year layout: the months queued stay the
/// same, a binding or a version added just before the edit counts, and the price does not depend on other documents.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class EditReaderCheckSqlTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Jan = 209701;
    private const int Feb = 209702;
    private const int Mar = 209703;

    /// <summary>Every sequence a period key may have within a year (<see cref="PeriodKey.IsValid"/>).</summary>
    private const int PeriodKeysOfYear = 99;

    private const int MaxPagesPerSeek = 4;

    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly int[] OnlyEdited = [Jan];
    private static readonly int[] WholeYear = [Jan, Feb, Mar];

    /// <summary>What the methodology does with the edited column.</summary>
    public enum Reader
    {
        /// <summary>A script that reads the column.</summary>
        ScriptReads,

        /// <summary>A script that reads another column.</summary>
        ScriptReadsOther,

        /// <summary>A formula version: read fields are not recorded, so it counts as a reader.</summary>
        Formulas,

        /// <summary>A script that reads the column, but the version is a draft.</summary>
        Draft,

        /// <summary>A script that reads the column, but the binding is switched off.</summary>
        InactiveBinding,
    }

    /// <summary>The set of queued months for both layouts and both engines: the same before and after the change.</summary>
    [Theory]
    [InlineData(true, Reader.ScriptReads, true)]
    [InlineData(true, Reader.ScriptReadsOther, false)]
    [InlineData(true, Reader.Formulas, true)]
    [InlineData(true, Reader.Draft, false)]
    [InlineData(true, Reader.InactiveBinding, false)]
    [InlineData(false, Reader.ScriptReads, false)]
    [InlineData(false, Reader.Formulas, false)]
    public async Task Queued_months_are_the_same(bool yearLayout, Reader reader, bool wakesTheYear)
    {
        var s = await ArrangeAsync();
        await BindAsync(s, s.Doc.TableDefId, s.Doc.ColumnDefIds[^1], reader);

        Assert.Equal(wakesTheYear ? WholeYear : OnlyEdited, await QueuedAsync(s, yearLayout));
    }

    /// <summary>
    /// The reader is bound to a table whose only instance of the year is in March; the same table in another year, and the
    /// same binding for another document, do not count.
    /// </summary>
    [Theory]
    [InlineData(Mar, true)]
    [InlineData(209603, false)]
    [InlineData(209801, false)]
    public async Task A_reader_bound_to_a_table_of_another_month_counts_only_within_the_year(int instancePeriod, bool wakesTheYear)
    {
        var s = await ArrangeAsync();
        var other = await s.Builder.BuildAsync(periodKey: Jan);
        await InsertInstanceAsync(s.Doc.DocumentId, other.TableDefId, instancePeriod);
        await BindAsync(s, other.TableDefId, other.ColumnDefIds[^1], Reader.ScriptReads);

        Assert.Equal(wakesTheYear ? WholeYear : OnlyEdited, await QueuedAsync(s, yearLayout: true));
    }

    /// <summary>fx-common-column-freshness: a script that takes the edited column from ANOTHER table names the table, not the column.</summary>
    [Fact]
    public async Task A_script_that_reads_the_table_of_the_column_wakes_the_year()
    {
        var s = await ArrangeAsync();
        var version = await BindAsync(s, s.Doc.TableDefId, s.Doc.ColumnDefIds[^1], Reader.ScriptReadsOther);
        Assert.Equal(OnlyEdited, await QueuedAsync(s, yearLayout: true));

        await ExecuteAsync(
            $"""
            INSERT INTO calc.MethodologyReadTable (MethodologyVersionId, TableCode)
            SELECT {version}, t.Code FROM cfg.TableDef AS t WHERE t.Id = @id;
            """,
            s.Doc.TableDefId);
        Assert.Equal(WholeYear, await QueuedAsync(s, yearLayout: true));
    }

    /// <summary>AC-D2: nothing is remembered between edits, in one context and for one document.</summary>
    [Fact]
    public async Task A_binding_and_a_version_added_just_before_the_edit_count()
    {
        var s = await ArrangeAsync();
        await using var db = s.Builder.CreateContext();
        Assert.Equal(OnlyEdited, await QueuedAsync(s, yearLayout: true, db));

        var draft = await BindAsync(s, s.Doc.TableDefId, s.Doc.ColumnDefIds[^1], Reader.Draft);
        Assert.Equal(OnlyEdited, await QueuedAsync(s, yearLayout: true, db));

        await PublishAsync(s, draft);
        Assert.Equal(WholeYear, await QueuedAsync(s, yearLayout: true, db));
    }

    /// <summary>
    /// fx-silent-limits-recalc: the reader is the last of 501 published versions bound to the table, or the edited column is the
    /// last of 20 001 fields of a script. Both were cut without a word (500 versions, 20 000 fields): the other months of the
    /// year were not queued and kept the old number.
    /// </summary>
    [Theory]
    [InlineData(500, 0)]
    [InlineData(0, 20_000)]
    public async Task A_reader_beyond_the_old_limits_wakes_the_year(int olderVersions, int otherFields)
    {
        var s = await ArrangeAsync();
        var version = 0;
        var tag = "ERL" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        try
        {
            // Older versions bound to the same column; each has recorded that it reads nothing of the table.
            await ExecuteAsync(
                $"""
                INSERT INTO calc.Methodology (Code, NameL10n)
                SELECT TOP ({olderVersions}) CONCAT(N'{tag}_', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), CONCAT(NCHAR(123), N'"en":"m"', NCHAR(125))
                  FROM sys.all_columns;
                INSERT INTO calc.MethodologyVersion
                       (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, Engine, PublishedAt, EffectiveFrom, ChangeReason)
                SELECT m.Id, N'1.0', 1, {(int)TemplateVersionStatus.Published}, SYSUTCDATETIME(), 1, {(int)MethodologyEngine.Script},
                       SYSUTCDATETIME(), '2026-01-01', N'limit' FROM calc.Methodology AS m WHERE m.Code LIKE N'{tag}%';
                INSERT INTO calc.MethodologyReadField (MethodologyVersionId, FieldCode, OtherMonths)
                SELECT v.Id, N'', 0 FROM calc.MethodologyVersion AS v JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{tag}%';
                INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
                SELECT {s.Doc.TableDefId}, @id, m.Id, N'E', CONCAT(NCHAR(123), NCHAR(125)), 1 FROM calc.Methodology AS m WHERE m.Code LIKE N'{tag}%';
                """,
                s.Doc.ColumnDefIds[^1]);
            Assert.Equal(OnlyEdited, await QueuedAsync(s, yearLayout: true));

            version = await BindAsync(s, s.Doc.TableDefId, s.Doc.ColumnDefIds[^1], Reader.ScriptReads);
            await ExecuteAsync(
                $"""
                INSERT INTO calc.MethodologyReadField (MethodologyVersionId, FieldCode, OtherMonths)
                SELECT TOP ({otherFields}) @id, CONCAT(N'A_', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), 0
                  FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b
                """,
                version);

            Assert.Equal(WholeYear, await QueuedAsync(s, yearLayout: true));
        }
        finally
        {
            await ExecuteAsync(
                $"""
                DELETE b FROM cfg.CalculationBinding AS b JOIN calc.Methodology AS m ON m.Id = b.MethodologyId WHERE m.Code LIKE N'{tag}%';
                DELETE f FROM calc.MethodologyReadField AS f JOIN calc.MethodologyVersion AS v ON v.Id = f.MethodologyVersionId
                       JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{tag}%';
                DELETE v FROM calc.MethodologyVersion AS v JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{tag}%';
                DELETE FROM calc.Methodology WHERE Code LIKE N'{tag}%';
                DELETE FROM calc.MethodologyReadField WHERE MethodologyVersionId = @id AND FieldCode LIKE N'A[_]%';
                """,
                version);
        }
    }

    /// <summary>AC-P (c): the reader check next to 1 and next to 20 documents: one seek per period key of the year.</summary>
    /// <remarks>
    /// Not "equal to the page": a seek of an empty range that lands on the end of an index page reads on into the next ones,
    /// and where the pages end depends on the neighbours (measured here: 2 to 3.3 pages a seek on a two-level index). So the
    /// number of seeks is equal and the price of a seek has a ceiling; a scan of the year fails the first assertion.
    /// </remarks>
    [Fact]
    public async Task Reads_do_not_depend_on_other_documents()
    {
        var s = await ArrangeAsync();
        await BindAsync(s, s.Doc.TableDefId, s.Doc.ColumnDefIds[^1], Reader.ScriptReads);

        var recorder = new Recorder();
        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
                         .UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options))
        {
            Assert.Equal(WholeYear, await QueuedAsync(s, yearLayout: true, db));
        }

        // The check itself: from the first query about versions or bindings of the year to the read fields of the versions.
        var last = recorder.Commands.FindIndex(c => c.Text.Contains("[MethodologyReadField]", StringComparison.Ordinal));
        Assert.True(last > 0, "The reader check was not recorded.");
        var versions = recorder.Commands.FindIndex(c => c.Text.Contains("[MethodologyVersion]", StringComparison.Ordinal));
        Assert.True(versions >= 0, "The version query was not recorded.");
        var nested = recorder.Commands[versions].Text.Contains("[TableInstance]", StringComparison.Ordinal);
        var check = recorder.Commands.Skip(nested ? versions : versions - 2).Take(last - (nested ? versions : versions - 2)).ToList();

        var neighbours = new List<long>();
        try
        {
            neighbours.Add(await NeighbourAsync(s));
            var few = await ReadsAsync(check);
            while (neighbours.Count < 20)
            {
                neighbours.Add(await NeighbourAsync(s));
            }

            var many = await ReadsAsync(check);
            output.WriteLine($"Reader check, {check.Count} commands: {few.Reads} reads next to 1 document, {many.Reads} next to 20.");

            Assert.True(
                !nested, $"Versions are searched through table instances of the whole year: {few.Reads} reads next to 1 document, {many.Reads} next to 20.");
            Assert.InRange(check.Count, 1, 3);
            Assert.Equal(PeriodKeysOfYear, few.InstanceSeeks);
            Assert.Equal(PeriodKeysOfYear, many.InstanceSeeks);
            Assert.InRange(few.InstanceReads, 1, PeriodKeysOfYear * MaxPagesPerSeek);
            Assert.InRange(many.InstanceReads, 1, PeriodKeysOfYear * MaxPagesPerSeek);
        }
        finally
        {
            foreach (var id in neighbours)
            {
                await ExecuteAsync("DELETE FROM doc.TableInstance WHERE DocumentId = @id AND PeriodKey > 209700 AND PeriodKey < 209800 AND PeriodKey <> 209701;", id);
            }
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private sealed record Scenario(TestDocumentBuilder Builder, TestDocument Doc, string ColumnCode);

    private sealed record Command(string Text, IReadOnlyList<(string Name, object? Value, SqlDbType Type, int Size)> Parameters);

    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: Jan);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Feb));
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Mar));
        await using var db = builder.CreateContext();
        var code = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == doc.ColumnDefIds[0]).Select(c => c.Code).SingleAsync();
        return new Scenario(builder, doc, code);
    }

    /// <summary>A methodology with one version bound to the column; returns the version.</summary>
    private static async Task<int> BindAsync(Scenario s, int tableDefId, int columnDefId, Reader reader)
    {
        await using var db = s.Builder.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create($"ER_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now,
            reader == Reader.Formulas ? MethodologyEngine.Formulas : MethodologyEngine.Script);
        if (reader != Reader.Draft)
        {
            version.Publish(2, "reader check", new DateOnly(2026, 1, 1), testsPassed: true, Now);
        }

        db.MethodologyVersions.Add(version);
        var binding = new CalculationBinding(tableDefId, columnDefId, methodology.Id, "E_CO2", "{}");
        if (reader == Reader.InactiveBinding)
        {
            binding.Update("{}", isActive: false);
        }

        db.CalculationBindings.Add(binding);
        await db.SaveChangesAsync();

        if (reader != Reader.Formulas)
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
            db.MethodologyReadFields.Add(new MethodologyReadField(
                version.Id, reader == Reader.ScriptReadsOther ? "SomethingElse" : s.ColumnCode, otherMonths: false));
            await db.SaveChangesAsync();
        }

        return version.Id;
    }

    private static async Task PublishAsync(Scenario s, int versionId)
    {
        await using var db = s.Builder.CreateContext();
        var version = await db.MethodologyVersions.SingleAsync(v => v.Id == versionId);
        version.Publish(2, "reader check", new DateOnly(2026, 1, 1), testsPassed: true, Now);
        await db.SaveChangesAsync();
    }

    /// <summary>Months queued after an edit of the January row in a column that is not a month column.</summary>
    private static async Task<int[]> QueuedAsync(Scenario s, bool yearLayout, EcrDbContext? context = null)
    {
        var columnId = s.Doc.ColumnDefIds[0];
        var column = new ColumnDef(
            s.Doc.TableDefId, EcrCode.Create(s.ColumnCode),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "c" }), 1, CellDataType.Decimal);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(column, columnId);
        await using var templates = s.Builder.CreateContext();
        var sheets = await templates.SheetDefs.AsNoTracking().Include(x => x.Tables).Where(x => x.Id == s.Doc.SheetDefId).ToListAsync();
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(s.Doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            s.Doc.TemplateVersionId, 0, sheets, new Dictionary<int, ColumnDef> { [columnId] = column },
            new Dictionary<(int, string), RowDef>()));
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true);
        layouts.IsYearVersion(s.Doc.TemplateVersionId).Returns(yearLayout);

        var db = context ?? s.Builder.CreateContext();
        try
        {
            // Called directly: the gate before it ("is any table bound at all") is not what is tested here.
            var months = await new EditAutoRecalculation(
                db, Substitute.For<ICalculationTrigger>(), metadata: metadata, layouts: layouts).WithReaderMonthsAsync(
                s.Doc.DocumentId, [Jan], new HashSet<int> { s.Doc.TemplateVersionId },
                new Dictionary<int, IReadOnlySet<int>> { [Jan] = new HashSet<int> { columnId } }, CancellationToken.None);
            return [.. months];
        }
        finally
        {
            if (context is null)
            {
                await db.DisposeAsync();
            }
        }
    }

    /// <summary>Another document with an instance of many tables in every month of the year.</summary>
    private static async Task<long> NeighbourAsync(Scenario s)
    {
        var doc = await s.Builder.BuildAsync(periodKey: Jan, columnCount: 1, rowCount: 0);
        await using var connection = new SqlConnection(s.Builder.CreateContext().Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT m.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, @doc, t.Id, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM (VALUES (209702), (209703), (209704), (209705), (209706), (209707),
                           (209708), (209709), (209710), (209711), (209712)) AS m (PeriodKey)
             CROSS JOIN (SELECT TOP (60) Id FROM cfg.TableDef ORDER BY Id) AS t;
            """;
        command.Parameters.Add("@doc", SqlDbType.BigInt).Value = doc.DocumentId;
        await command.ExecuteNonQueryAsync();
        return doc.DocumentId;
    }

    private Task InsertInstanceAsync(long documentId, int tableDefId, int periodKey)
        => ExecuteAsync(
            $"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({periodKey}, NEXT VALUE FOR doc.TableInstanceSeq, @id, {tableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME());
            """,
            documentId);

    private async Task ExecuteAsync(string text, long id)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<(long Reads, long InstanceSeeks, long InstanceReads)> ReadsAsync(IEnumerable<Command> commands)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);

        foreach (var recorded in commands)
        {
            await using var replay = connection.CreateCommand();
            replay.CommandText = $"SET STATISTICS IO ON;\n{recorded.Text}\nOPTION (RECOMPILE);\nSET STATISTICS IO OFF;";
            foreach (var (name, value, type, size) in recorded.Parameters)
            {
                replay.Parameters.Add(name, type, size).Value = value ?? DBNull.Value;
            }

            // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
            await replay.ExecuteNonQueryAsync();
        }

        var tables = messages
            .SelectMany(m => Regex.Matches(
                m, @"Table '(\w+)'\. Scan count (\d+), logical reads (\d+)", RegexOptions.None, TimeSpan.FromSeconds(5)))
            .Select(m => (
                Table: m.Groups[1].Value,
                Scans: long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                Reads: long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)))
            .ToList();
        Assert.NotEmpty(tables);
        var instances = tables.Where(m => m.Table == "TableInstance").ToList();
        return (tables.Sum(m => m.Reads), instances.Sum(m => m.Scans), instances.Sum(m => m.Reads));
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<Command> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            Commands.Add(new Command(
                command.CommandText,
                [.. command.Parameters.OfType<SqlParameter>().Select(p => (p.ParameterName, p.Value, p.SqlDbType, p.Size))]));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
