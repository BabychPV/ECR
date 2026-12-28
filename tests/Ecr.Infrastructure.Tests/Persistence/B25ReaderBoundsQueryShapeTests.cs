// tests/Ecr.Infrastructure.Tests/Persistence/B25ReaderBoundsQueryShapeTests.cs
using System.Data.Common;
using Ecr.Application.Common;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Graph;
using Ecr.Expressions.Parsing;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// b25 (репетиція пачки): форма запитів, що на копії live давали 503 і секунди, — без вимірювання часу. Виконавець передачі
/// бачить одну таблицю, тож схованого йому — майже вся структура всіх версій проєкту.
/// </summary>
/// <remarks>
/// Мутації: рахувати межі над рядками журналу (прибрати <c>DISTINCT</c> у <c>LateEditColumns</c>) чи вертати пари в SQL
/// (<c>VisibleSheetsAsync</c> → підзапит <c>HiddenParticipantSheetRows</c>) → перший/другий тест червоні; повернути
/// <c>JOIN OPENJSON({lists})</c> у зведення → третій; тексти формул знову на кожен період чи мовний
/// <c>LIKE</c> → четвертий; кешувати чернетку чи версію незакоміченӧї публікації → п'ятий; розбирати формули на кожну
/// збірку графа → шостий.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "b25-perf")]
public sealed class B25ReaderBoundsQueryShapeTests(SqlServerFixture sql)
{
    private const int Year = 2093;
    private const int Period = (Year * 100) + 5;
    private static readonly DateTime Now = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>Схованого стільки, скільки в багатоверсійному Land: кожна пара в SQL — мегабайти тексту.</summary>
    private static readonly int[] ManyIds = [.. Enumerable.Range(1_500_000_000, 20_000)];

    [Fact]
    public async Task Перелік_виконавця_не_везе_схованих_пар_у_базу_і_позначка_лишається_правильною()
    {
        var seen = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        await LateEditsAsync(seen.DocumentId, seen.ColumnDefIds[0], 40);
        await LateEditsAsync(seen.DocumentId, seen.ColumnDefIds[1], 3);
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var store = new DocumentStore(db);

        async Task<bool> MarkAsync(params int[] hiddenColumns)
        {
            var filter = Participant(seen, hiddenColumns: [.. ManyIds, .. hiddenColumns]);
            recorder.Clear();
            var page = await store.ListAsync(
                seen.ProjectId, new PeriodKeyFilter(null), filter, new CursorRequest(Limit: 50), [seen.ProjectId], CancellationToken.None);
            var filtered = await store.ListAsync(
                seen.ProjectId, new PeriodKeyFilter(null), filter with { HasLateEdits = true }, new CursorRequest(Limit: 50),
                [seen.ProjectId], CancellationToken.None);
            var mark = page.Items.Single(d => d.Id == seen.DocumentId).HasLateEdits;
            Assert.Equal(mark, filtered.Items.Any(d => d.Id == seen.DocumentId));
            Assert.Equal(mark, await store.HasVisibleLateEditsAsync(seen.DocumentId, new PeriodKeyFilter(null), filter, CancellationToken.None));
            return mark;
        }

        Assert.True(await MarkAsync(seen.ColumnDefIds[0]));
        Assert.False(await MarkAsync(seen.ColumnDefIds[0], seen.ColumnDefIds[1]));

        AssertSmall(recorder);
        var late = recorder.Texts.Where(t => t.Contains("aud.CellChange", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(late);
        Assert.All(late, t => Assert.Contains("SELECT DISTINCT c.DocumentId, c.ColumnDefId", t, StringComparison.Ordinal));
    }

    /// <summary>
    /// perf-doc-card: for a reader from whom nothing is hidden one late edit answers the question. Before, every late edit of the
    /// document was read: the card of a document with 68 631 of them took 58-123 ms CPU for a yes.
    /// </summary>
    [Fact]
    public async Task The_mark_of_late_edits_costs_the_same_for_ten_edits_and_for_ten_thousand()
    {
        var few = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        var many = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        var none = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        await LateEditsAsync(few.DocumentId, few.ColumnDefIds[0], 10);
        foreach (var _ in Enumerable.Range(0, 10))
        {
            await LateEditsAsync(many.DocumentId, many.ColumnDefIds[0], 1_000);
        }

        var fewPages = await LateEditPagesAsync(few.DocumentId, expected: true);
        var manyPages = await LateEditPagesAsync(many.DocumentId, expected: true);
        _ = await LateEditPagesAsync(none.DocumentId, expected: false);

        Assert.True(manyPages <= fewPages + 3, $"10 late edits: {fewPages} pages, 10 000: {manyPages}.");
    }

    /// <summary>
    /// G01-C5: for a reader with limits the server looks only at the document asked about: the late edits of others never come into the price
    /// of a card. A page of several documents: <see cref="DocumentCardJournalIndexTests"/>.
    /// </summary>
    [Fact]
    [Trait("Finding", "G01-C5")]
    public async Task The_mark_for_a_reader_with_limits_does_not_cost_more_with_late_edits_of_other_documents()
    {
        var asked = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        await LateEditsAsync(asked.DocumentId, asked.ColumnDefIds[0], 1);
        var limited = Participant(asked, hiddenColumns: [asked.ColumnDefIds[0]]);

        var before = await LateEditPagesAsync(asked.DocumentId, expected: false, limited);
        foreach (var _ in Enumerable.Range(0, 20))
        {
            await LateEditsAsync(other.DocumentId, other.ColumnDefIds[0], 1_000);
        }

        var after = await LateEditPagesAsync(asked.DocumentId, expected: false, limited);

        Assert.True(after <= before + 8, $"{before} pages, and {after} beside 20 000 late edits of another document.");
    }

    /// <summary>
    /// Pages of <c>aud.CellChange</c> that the mark of the document reads, for one month and for all. The command of the store is recorded
    /// and run again with <c>ExecuteNonQuery</c>: the messages of <c>STATISTICS IO</c> do not reach an asynchronous reader.
    /// </summary>
    private async Task<int> LateEditPagesAsync(long documentId, bool expected, DocumentListFilter limits = default)
    {
        var commands = new CommandCopies("aud.CellChange");
        await using (var db = sql.CreateContext(commands))
        {
            var store = new DocumentStore(db);
            foreach (var period in new int?[] { Period, null })
            {
                Assert.Equal(expected, await store.HasVisibleLateEditsAsync(
                    documentId, new PeriodKeyFilter(period), limits, CancellationToken.None));
            }
        }

        Assert.Equal(2, commands.Copies.Count);

        var messages = new List<string>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await connection.OpenAsync();
        foreach (var (text, parameters) in commands.Copies)
        {
            await using var replay = connection.CreateCommand();
            replay.CommandText = "SET STATISTICS IO ON;\n" + text;
            replay.Parameters.AddRange(parameters);
            await replay.ExecuteNonQueryAsync();
        }

        var pages = messages
            .SelectMany(m => System.Text.RegularExpressions.Regex.Matches(m, @"'CellChange'\.\s+Scan count \d+, logical reads (\d+)"))
            .Sum(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(pages > 0, "No STATISTICS IO line for CellChange. Received: " + string.Join(" | ", messages));
        return pages;
    }

    [Fact]
    public async Task Смуга_року_і_фільтр_стану_виконавця_не_везуть_схованих_пар_у_базу()
    {
        var seen = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var store = new DocumentStore(db);
        var filter = Participant(seen, hiddenSheets: ManyIds) with { Year = Year };

        var page = await store.ListAsync(
            seen.ProjectId, new PeriodKeyFilter(null), filter, new CursorRequest(Limit: 50), [seen.ProjectId], CancellationToken.None);
        var drafts = await store.ListAsync(
            seen.ProjectId, new PeriodKeyFilter(null), filter with { State = DocumentStatus.Draft }, new CursorRequest(Limit: 50),
            [seen.ProjectId], CancellationToken.None);
        var approved = await store.ListAsync(
            seen.ProjectId, new PeriodKeyFilter(Period), filter with { State = DocumentStatus.Approved, Year = null },
            new CursorRequest(Limit: 50), [seen.ProjectId], CancellationToken.None);

        Assert.Contains(page.Items.Single(d => d.Id == seen.DocumentId).PeriodStates!, s => s.PeriodKey == Period);
        Assert.Contains(drafts.Items, d => d.Id == seen.DocumentId);
        Assert.DoesNotContain(approved.Items, d => d.Id == seen.DocumentId);
        AssertSmall(recorder);
    }

    [Fact]
    public async Task Зведення_тримає_сховане_в_табличній_змінній_а_не_розбирає_на_рядок()
    {
        var seen = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var restrictions = new SummaryRestrictions(
            [], [], new ParticipantSummaryScope(
                [seen.DocumentId], [],
                // The last one is the first one again for the server: the key of the table variable must not stumble over it.
                [.. Enumerable.Range(0, 500).Select(i => (seen.DocumentId, $"HID{i}")), (seen.DocumentId, "hid0")]));

        _ = await new DocumentListSummaryStore(db).SummarizeAsync(null, Period, [], restrictions, 1, CancellationToken.None);
        _ = await new DocumentListSummaryStore(db).SummarizeYearAsync(null, Year, [], restrictions, 1, CancellationToken.None);

        var summaries = recorder.Texts.Where(t => t.Contains("SheetsTotal", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, summaries.Count);
        Assert.All(summaries, t =>
        {
            // JSON із кодами аркушів розбирається рівно раз — у вставці табличної змінної, а не в корельованих підзапитах.
            Assert.Equal(1, t.Split("c nvarchar(200) '$.C'", StringSplitOptions.None).Length - 1);
            Assert.Contains("JOIN @hidden hp", t, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// b29 role-scope-lows (AC-1, LOW огляду role-sheet-scope): переліки межі читача (проєкти, власні, надання, заборонені,
    /// звужена роль) у смузі за період і за рік — в ОДНІЙ табличній змінній з ключем; у головному запиті OPENJSON лишається лише
    /// приєднання ключів «без погодження» смуги періоду.
    /// F330: each table variable costs the strip some milliseconds, so their number is held too. Доти — по OPENJSON на кожну перевірку рядка документа (13 у смузі року).
    /// </summary>
    /// <remarks>Мутація: повернути будь-який <c>IN (SELECT … FROM OPENJSON({lists}) …)</c> у предикат — червоний.</remarks>
    [Fact]
    public async Task Смуга_тримає_переліки_межі_читача_в_табличних_змінних_а_не_в_предикаті_рядка()
    {
        var seen = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var restrictions = new SummaryRestrictions([], [], new ParticipantSummaryScope([seen.DocumentId], [], []));

        var period = await new DocumentListSummaryStore(db)
            .SummarizeAsync(null, Period, [seen.ProjectId], restrictions, 1, CancellationToken.None);
        var year = await new DocumentListSummaryStore(db)
            .SummarizeYearAsync(null, Year, [seen.ProjectId], restrictions, 1, CancellationToken.None);

        var summaries = recorder.Texts.Where(t => t.Contains("SheetsTotal", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, summaries.Count);
        int[] tables = [3, 6];   // The list, the hidden sheets and the versions; for a year also the projects and two for the sheets by version.
        Assert.Equal(tables, summaries.Select(t => t.Split(" TABLE (", StringSplitOptions.None).Length - 1));
        Assert.All(summaries, t =>
        {
            var main = t[t.IndexOf("AS Draft", StringComparison.Ordinal)..];
            Assert.True(
                main.Split("OPENJSON", StringSplitOptions.None).Length - 1 <= 1,
                "OPENJSON у головному запиті смуги: " + (main.Split("OPENJSON", StringSplitOptions.None).Length - 1));
            Assert.Contains("FROM @list", main, StringComparison.Ordinal);
        });

        // Документ свого проєкту лишається в смузі (поведінка та сама).
        Assert.True(period.Draft + period.PartlySubmitted + period.Submitted + period.Approved + period.Rejected + period.NoApproval >= 1);
        Assert.True(year.Draft + year.PartlySubmitted + year.Submitted + year.Approved + year.Rejected + year.NoApproval >= 1);
    }

    [Fact]
    public async Task Пряме_посилання_за_рік_читає_тексти_раз_на_версію_і_без_функції_версії()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var consumer = await builder.BuildAsync((Year * 100) + 1);
        foreach (var month in Enumerable.Range(2, 11))
        {
            await builder.AddPeriodInstanceAsync(consumer, new PeriodKey((Year * 100) + month));
        }

        await FormulaAsync(consumer, $"docvalue('NOSRC{_tag}', 'FG_Internal', 'Density20')");
        await PublishAsync(consumer);
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var mentions = new FormulaMentionCache();
        int[] months = [.. Enumerable.Range(1, 12).Select(m => (Year * 100) + m)];

        foreach (var _ in Enumerable.Range(0, 2))
        {
            var (found, owners) = await DirectSourceProjectCheck.ReadAsync(db, consumer.DocumentId, months, CancellationToken.None, mentions);
            Assert.Equal(12, owners.Count);
            Assert.All(months, m => Assert.Equal([$"NOSRC{_tag}"], found[m].Missing));
        }

        Assert.Equal(1, mentions.Loads);
        Assert.Single(recorder.Texts, t => t.Contains("[cfg].[FormulaDef]", StringComparison.Ordinal));
        Assert.All(
            recorder.Texts.Where(t => t.Contains("[FormulaDef]", StringComparison.Ordinal) || t.Contains("[MethodologyFormula]", StringComparison.Ordinal)),
            t =>
            {
                Assert.DoesNotContain("VersionOf", t, StringComparison.Ordinal);
                Assert.DoesNotContain("_CI_", t, StringComparison.Ordinal);
            });
    }

    [Fact]
    public async Task Кеш_текстів_не_тримає_чернетки_і_незакоміченої_публікації()
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        await FormulaAsync(document, $"DOCVALUE('A{_tag}', 'FG_Internal', 'Density20')");
        var mentions = new FormulaMentionCache();
        await using var db = sql.CreateContext();

        async Task<string[]> ReadAsync()
            => [.. (await mentions.GetAsync(db, [document.TemplateVersionId], "docvalue", CancellationToken.None))
                [document.TemplateVersionId].Select(f => f.Expression)];

        Assert.Single(await ReadAsync());
        await FormulaAsync(document, $"DOCVALUE('B{_tag}', 'FG_Internal', 'Density20')", column: 2);
        Assert.Equal(2, (await ReadAsync()).Length);

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}");
            Assert.Equal(2, (await ReadAsync()).Length);
            await transaction.RollbackAsync();
        }

        var loads = mentions.Loads;
        Assert.Equal(2, (await ReadAsync()).Length);
        Assert.Equal(loads + 1, mentions.Loads);

        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}");
        _ = await ReadAsync();
        loads = mentions.Loads;
        Assert.Equal(2, (await ReadAsync()).Length);
        Assert.Equal(loads, mentions.Loads);
    }

    [Fact]
    public async Task Друга_збірка_графа_не_розбирає_тих_самих_формул()
    {
        var registry = $"B25_{_tag}";
        await using (var seed = sql.CreateContext())
        {
            seed.RegistryDefs.Add(new RegistryDef(
                EcrCode.Create(registry), new LocalizedText(new Dictionary<string, string> { ["en"] = "r" }), isTemporal: false));
            await seed.SaveChangesAsync();
        }

        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period);
        var text = $"REGFIELD(REGFIND('{registry}', 'a'), 'VALUE')";
        await FormulaAsync(document, text);
        var engine = new CountingEngine(text);

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await using var db = sql.CreateContext();
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var graph = await new DependencyGraphProvider(
                    db, memory, engine, new MethodologyRegistryEdges(db),
                    new CacheLifetimes(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30), TimeSpan.Zero))
                .GetAsync(CancellationToken.None);
            Assert.Contains(graph.Edges, e => e.Kind == DependencyEdgeKind.TemplateFormula
                                              && e.To == new DependencyNodeRef(DependencyNodeKind.Template, document.TemplateId));
        }

        Assert.Equal(1, engine.Parses);
    }

    private static DocumentListFilter Participant(TestDocument document, int[]? hiddenSheets = null, int[]? hiddenColumns = null)
        => new(
            null, null,
            Participation: new DocumentParticipationFilter(
                1, Now, [],
                HiddenSheets: new HiddenPairCollection<long>([(document.DocumentId, hiddenSheets ?? [])]),
                HiddenColumns: new HiddenPairCollection<long>([(document.DocumentId, hiddenColumns ?? [])]),
                DocumentIds: [document.DocumentId]));

    private static void AssertSmall(Recorder recorder)
        => Assert.All(recorder.ParameterChars, chars => Assert.True(chars < 20_000, $"{chars} символів параметрів в одній команді"));

    private async Task LateEditsAsync(long documentId, int columnDefId, int count)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            SELECT TOP (@count) @at, @period, @document, 1, N'R1', @column, N'1', N'2', 1, N'UserEdit', 1 FROM sys.all_objects;
            """;
        command.Parameters.AddWithValue("@count", count);
        command.Parameters.AddWithValue("@at", DateTime.UtcNow);
        command.Parameters.AddWithValue("@period", Period);
        command.Parameters.AddWithValue("@document", documentId);
        command.Parameters.AddWithValue("@column", columnDefId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task FormulaAsync(TestDocument document, string expression, int column = 1)
    {
        await using var db = sql.CreateContext();
        var formula = new FormulaDef(document.TableDefId, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[column]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
    }

    private async Task PublishAsync(TestDocument document)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}");
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public List<int> ParameterChars { get; } = [];

        public void Clear()
        {
            Texts.Clear();
            ParameterChars.Clear();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            Texts.Add(command.CommandText);
            ParameterChars.Add(command.Parameters.Cast<DbParameter>().Sum(p => p.Value is string s ? s.Length : 0));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>Copies of the commands that read a table, to run them again.</summary>
    private sealed class CommandCopies(string table) : DbCommandInterceptor
    {
        public List<(string Text, SqlParameter[] Parameters)> Copies { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains(table, StringComparison.Ordinal))
            {
                Copies.Add((
                    command.CommandText,
                    [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class CountingEngine(string text) : IFormulaEngine
    {
        private readonly RealFormulaEngine _inner = new();

        public int Parses { get; private set; }

        public ParseResult Parse(string expression, ExpressionDialect dialect)
        {
            if (string.Equals(expression, text, StringComparison.Ordinal))
            {
                Parses++;
            }

            return _inner.Parse(expression, dialect);
        }

        public DependencyExtraction ExtractDependencies(
            ParsedExpression expression, TemplateVersionSnapshot? snapshot, DependencyContext context)
            => _inner.ExtractDependencies(expression, snapshot, context);

        public EvaluationResult Evaluate(
            ParsedExpression expression, IEvaluationContext context, NumericMode mode = NumericMode.Strict)
            => _inner.Evaluate(expression, context, mode);

        public OrderingResult BuildEvaluationOrder(IReadOnlyList<FormulaNode> nodes) => _inner.BuildEvaluationOrder(nodes);
    }
}