using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Deletion;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A database of its own: the tests switch its constraints and triggers off to fill every table that holds texts.</summary>
public sealed class RegistryUseDatabase : IAsyncLifetime
{
    private readonly SqlServerFixture _database = SqlServerFixture.WithOwnDatabase("_reguse");

    /// <summary>The connection string of that database.</summary>
    public string ConnectionString => _database.ConnectionString;

    /// <inheritdoc />
    public async Task InitializeAsync() => await _database.InitializeAsync();

    /// <inheritdoc />
    public async Task DisposeAsync() => await _database.DisposeAsync();
}

/// <summary>
/// "Where is the registry used" and the check before a deletion read every formula, script, rule, filter and setting. The search must be
/// cheap, and it must not lose a single use: a use nobody sees lets the registry be deleted.
/// </summary>
/// <remarks>
/// The reference is the former search, kept here word for word (<see cref="ReferenceSql"/>): <c>LIKE '%code%'</c> by the collation of the
/// column. With the pattern <c>%</c> the same statement returns every text there is, so the application judges all of them: that is the
/// complete answer, and the store has to give exactly it. Mutations: drop a source from the statement of the store; leave out the letter case;
/// drop the search by id. The former search itself is red on the complete answer: it looked for the id not in every source.
/// </remarks>
public sealed partial class RegistryUseSearchTests(RegistryUseDatabase database, ITestOutputHelper output) : IClassFixture<RegistryUseDatabase>
{
    /// <summary>Codes that are parts of one another, hold characters special to <c>LIKE</c>, letters with look-alikes, Cyrillic; ids likewise.</summary>
    private static readonly (int Id, string Code)[] Registries =
    [
        (9054, "FUEL_KIND"),
        (90541, "FUELXKIND"),
        (19054, "UEL_KIN"),
        (9055, "cl1"),
        (9056, "HCL15"),
        (9057, "Risk_Skis"),
        (9058, "A[B]%C"),
        (9059, "100%"),
        (9060, "\u0414\u041E\u0412_1"),
        (9061, "\u049A\u0430\u0437\u0430\u049B"),
        (9062, "RegistryDefId"),
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "registry-use-reads")]
    public async Task Search_finds_every_use_in_every_source_and_everything_the_former_search_found()
    {
        await using var connection = await PrepareAsync();
        var texts = Registries.SelectMany(r => Variants(r.Id, r.Code)).Distinct(StringComparer.Ordinal).ToList();
        await SeedEverySourceAsync(connection, texts);

        await using var db = Context();
        // Of the owners of the drafts (their codes are in no text) one is enough.
        var registries = await db.RegistryDefs.AsNoTracking().Where(r => r.Id <= 5_000_001).OrderBy(r => r.Id).Select(r => new { r.Id, r.Code }).ToListAsync();
        Assert.True(registries.Count >= Registries.Length);

        var sources = new HashSet<string>(StringComparer.Ordinal);
        var beyondFormer = new List<string>();
        foreach (var registry in registries)
        {
            var facts = await new RegistryDeletionStore(db).ReadFactsAsync(registry.Code, lockForChange: false, CancellationToken.None);
            Assert.NotNull(facts);
            var now = Recognised(facts, facts.Texts);
            var former = Recognised(facts, await ReferenceAsync(db, registry.Id, LikeOf(registry.Code), LikeOf(registry.Id.ToString(CultureInfo.InvariantCulture))));
            Assert.Empty(former.Except(now, StringComparer.Ordinal).Select(l => registry.Code + ": " + l));

            if (Array.Exists(Registries, r => r.Id == registry.Id))
            {
                var everything = await ReferenceAsync(db, registry.Id, "%", "%");
                Assert.Equal(Recognised(facts, everything), now);
                Assert.True(now.Count > 0, registry.Code);
                sources.UnionWith(now.Select(SourceOf));
                beyondFormer.AddRange(now.Except(former, StringComparer.Ordinal).Select(SourceOf));
            }
        }

        // Every source of texts took part, or an empty comparison would prove nothing.
        Assert.Equal(22, sources.Count);
        foreach (var group in beyondFormer.GroupBy(s => s, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            output.WriteLine($"beyond the former search: {group.Key} x{group.Count()}");
        }
    }

    /// <remarks>
    /// Processor time of the session (<c>sys.dm_exec_sessions</c>), not wall time, and as a share of what the former search costs on the
    /// same texts a moment earlier: a busy or slow machine changes both alike. The least of three runs each. Former search: 1.0 and more.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "registry-use-reads")]
    public async Task Search_costs_a_fraction_of_the_linguistic_comparison_and_a_constant_number_of_commands()
    {
        await using var connection = await PrepareAsync();
        const string code = "COST_KIND";
        const int id = 9100;
        await FillAsync(connection, "cfg.RegistryDef", "(SELECT 1 AS n)", new() { ["Id"] = "9100", ["Code"] = "N'COST_KIND'" });

        var commands = new CountCommands();
        await using var db = Context(commands);
        await db.Database.OpenConnectionAsync();
        await new RegistryDeletionStore(db).ReadFactsAsync(code, lockForChange: false, CancellationToken.None);
        var commandsBefore = commands.Count;

        const string numbers = "(SELECT TOP (20000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)";
        await FillAsync(connection, "cfg.FormulaDef", numbers, new()
        {
            ["Id"] = "6000000 + s.n",
            ["Expression"] = "REPLICATE(N'SUM([Sheet].[Table].[Column' + CAST(s.n % 97 AS nvarchar(9)) + N']) * [Row].[Density] / 1000.0 + ', 14)",
        });
        await FillAsync(connection, "calc.MethodologyVersion", $"(SELECT * FROM {numbers} AS x WHERE x.n <= 20)", new()
        {
            ["Id"] = "6000000 + s.n",
            ["MethodologyId"] = "6000000 + s.n",
            ["ScriptText"] = "REPLICATE(CAST(N'var x = row.Volume * row.Density / 1000; // emission of the source' + NCHAR(10) AS nvarchar(max)), 500)",
        });

        long former = long.MaxValue, now = long.MaxValue;
        var commandsAfter = 0;
        for (var run = 0; run < 3; run++)
        {
            var start = await CpuAsync(db);
            await ReferenceAsync(db, id, LikeOf(code), LikeOf("9100"));
            var middle = await CpuAsync(db);
            commands.Count = 0;
            await new RegistryDeletionStore(db).ReadFactsAsync(code, lockForChange: false, CancellationToken.None);
            commandsAfter = commands.Count;
            var end = await CpuAsync(db);
            former = Math.Min(former, middle - start);
            now = Math.Min(now, end - middle);
        }

        output.WriteLine($"former search {former} ms CPU, all facts of the registry now {now} ms CPU, {commandsAfter} commands");
        Assert.Equal(commandsBefore, commandsAfter);
        Assert.True(former > 300, $"The reference is too cheap to compare with: {former} ms.");
        Assert.True(now < former * 0.5, $"The facts of a registry cost {now} ms of processor time, the former search of the texts alone {former} ms.");
    }

    /// <summary>perf-registry-where-used: the size of a real configuration (420 scripts, 30,000 formulas, 150,000 columns), by command.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-registry-where-used")]
    public async Task Price_of_the_facts_by_command()
    {
        await using var connection = await PrepareAsync();
        const string code = "PRICE_KIND";
        await FillAsync(connection, "cfg.RegistryDef", "(SELECT 1 AS n)", new() { ["Id"] = "9200", ["Code"] = "N'PRICE_KIND'" });
        static string Numbers(int count)
            => $"(SELECT TOP ({count}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)";
        await FillAsync(connection, "cfg.FormulaDef", Numbers(30_000), new()
        {
            ["Id"] = "7000000 + s.n",
            ["Expression"] = "CASE WHEN s.n = 15000 THEN N'1 + price_kind' ELSE "
                + "REPLICATE(N'SUM([Sheet].[Table].[Column' + CAST(s.n % 97 AS nvarchar(9)) + N']) * [Row].[Density] / 1000.0 + ', 1 + s.n % 8) END",
        });
        await FillAsync(connection, "calc.Methodology", Numbers(420), new() { ["Id"] = "7000000 + s.n" });
        await FillAsync(connection, "calc.MethodologyVersion", Numbers(420), new()
        {
            ["Id"] = "7000000 + s.n",
            ["MethodologyId"] = "7000000 + s.n",
            ["ScriptText"] = "REPLICATE(CAST(N'var x = row.Volume * row.Density / 1000; // emission of the source' + NCHAR(10) AS nvarchar(max)), 450)",
        });
        await FillAsync(connection, "cfg.ColumnDef", Numbers(150_000), new() { ["Id"] = "7000000 + s.n" });
        await FillAsync(connection, "cfg.RowDef", Numbers(50_000), new() { ["Id"] = "7000000 + s.n" });
        await FillAsync(connection, "cfg.FormulaDependency", Numbers(150_000), new() { ["Id"] = "7000000 + s.n" });

        await using var db = Context();
        await db.Database.OpenConnectionAsync();
        for (var run = 0; run < 4; run++)
        {
            var start = await CpuAsync(db);
            var facts = await new RegistryDeletionStore(db).ReadFactsAsync(code, lockForChange: false, CancellationToken.None);
            output.WriteLine($"run {run}: {await CpuAsync(db) - start} ms CPU");

            // A price is worth something only with the complete answer: the one formula of the 30,000 that names the registry, and nothing else.
            Assert.NotNull(facts);
            Assert.Equal([RegistryDeletionHandler.ExpressionKind + "|cfg.FormulaDef#7015000"], Recognised(facts, facts.Texts));
        }

        // Only plans of this database: the text of another one opens that database (PlanCache).
        var statements = await db.Database.SqlQueryRaw<string>("""
            SET NOCOUNT ON;
            DECLARE @own TABLE (plan_handle varbinary(64) PRIMARY KEY);
            INSERT @own
            SELECT cp.plan_handle
              FROM sys.dm_exec_cached_plans AS cp
             CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) AS a
             WHERE a.attribute = N'dbid' AND TRY_CONVERT(int, a.value) = DB_ID();

            DECLARE @stats TABLE (sql_handle varbinary(64), min_worker_time bigint, last_logical_reads bigint, last_dop bigint);
            INSERT @stats
            SELECT q.sql_handle, q.min_worker_time, q.last_logical_reads, q.last_dop
              FROM sys.dm_exec_query_stats AS q
              JOIN @own AS o ON o.plan_handle = q.plan_handle
             WHERE q.last_execution_time > DATEADD(SECOND, -60, GETDATE()) AND q.execution_count = 4;

            SELECT TOP (15) CONCAT(qs.min_worker_time / 1000, N' ms, ', qs.last_logical_reads, N' pages, dop ', qs.last_dop, N': ',
                   REPLACE(REPLACE(SUBSTRING(t.text, CHARINDEX(N'SELECT', t.text), 260), NCHAR(13), N' '), NCHAR(10), N' ')) AS Value
              FROM @stats AS qs
             CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t
             ORDER BY qs.min_worker_time DESC
            """).ToListAsync();
        statements.ForEach(output.WriteLine);
    }

    /// <summary>What the application takes as a use, by kind and place; the tables of references are left out.</summary>
    private static List<string> Recognised(RegistryDeletionFacts facts, IReadOnlyList<RegistryTextSource> texts)
        =>
        [
            .. RegistryDeletionHandler.Blockers(facts with
                {
                    References = [],
                    Texts = [.. texts.Select(t => t with { Blocks = true })],
                })
                .Where(b => b.Kind is RegistryDeletionHandler.ScriptKind or RegistryDeletionHandler.ExpressionKind)
                .Select(b => b.Kind + "|" + b.Location)
                .Order(StringComparer.Ordinal),
        ];

    /// <summary>The place without its numbers: which source of texts it is.</summary>
    private static string SourceOf(string place)
        => Regex.Replace(Regex.Replace(place, @"\|registry \S+", "|registry"), "x?[0-9]+", "#");

    /// <summary>The former escaping of a value for <c>LIKE</c>.</summary>
    private static string LikeOf(string value)
        => "%" + value.Replace("[", "[[]", StringComparison.Ordinal).Replace("%", "[%]", StringComparison.Ordinal)
            .Replace("_", "[_]", StringComparison.Ordinal) + "%";

    /// <summary>Texts around one registry: uses, near misses, and what only one of the two comparisons takes as equal.</summary>
    private static IEnumerable<string> Variants(int id, string code)
    {
        var mixed = string.Concat(code.Select((c, i) => i % 2 == 0 ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c)));
        var number = id.ToString(CultureInfo.InvariantCulture);
        yield return code;
        yield return code.ToLowerInvariant();
        yield return code.ToUpperInvariant();
        yield return "1 + " + mixed;
        yield return mixed + " + 1";
        yield return "a\r\n(" + code + ")\tb";
        yield return "x" + code;
        yield return code + "x";
        yield return code + "1";
        yield return code + "_2";
        yield return code.Replace('_', 'Z') + " = 1";
        yield return "[" + code + "].[" + code + "]";
        yield return $"rows from T1;\nvar x = REGFIND(\"{mixed}\", \"k\", row.A);";
        yield return $"rows from T1;\nvar x = REGFIND(\"{code}9\", \"k\", row.A); // {code}";

        // Look-alikes: the Kelvin sign, the long s, dotted and dotless i, full width, an ignorable character, a combining mark.
        yield return "a " + code.ToUpperInvariant().Replace('K', '\u212A') + " b";
        yield return "a " + code.ToUpperInvariant().Replace('S', '\u017F') + " b";
        yield return "a " + code.ToUpperInvariant().Replace('I', '\u0130') + " b";
        yield return "a " + code.ToUpperInvariant().Replace('I', '\u0131') + " b";
        yield return "a " + string.Concat(code.Select(c => c is > ' ' and < '\u007F' ? (char)(c + 0xFEE0) : c)) + " b";
        yield return "a " + code[..1] + "\u00AD" + code[1..] + " b";
        yield return "a " + code + "\u0301 b";
        yield return "a " + string.Concat(code.Select(c => c is > ' ' and < '\u007F' ? (char)(c + 0xFEE0) : c)) + $" RegistryDefId = {number}";

        yield return $$"""{"refRegistryDefId":{{number}}}""";
        yield return $$"""{"REFREGISTRYDEFID" : "{{number}}", "other": 1}""";
        yield return $$"""{"refRegistryDefId":{{number}}1}""";
        yield return $$"""{"value":{{number}}}""";
        yield return $$"""{"{{code}}":{"registryDefId":1,"value":{{number}} } }""";
    }

    /// <summary>Puts every text into every column the search reads; <c>NULL</c> and empty texts too.</summary>
    private static async Task SeedEverySourceAsync(SqlConnection connection, List<string> texts)
    {
        // A temporary table made by a command with parameters is gone after that command.
        await ExecuteAsync(connection, """
            CREATE TABLE #registries (n int NOT NULL PRIMARY KEY, code nvarchar(64) NOT NULL);
            CREATE TABLE #texts (n int NOT NULL PRIMARY KEY, t nvarchar(max) NULL);
            """);
        await ExecuteAsync(connection, """
            INSERT #registries SELECT r.id, r.code FROM OPENJSON(@json) WITH (id int '$.Id', code nvarchar(64) '$.Code') AS r
             WHERE NOT EXISTS (SELECT 1 FROM cfg.RegistryDef AS d WHERE d.Id = r.id); -- The other tests of the class use the same registries.
            """, JsonSerializer.Serialize(Registries.Select(r => new { r.Id, r.Code })));
        await FillAsync(connection, "cfg.RegistryDef", "#registries", new() { ["Id"] = "s.n", ["Code"] = "s.code" });

        await ExecuteAsync(connection, """
            INSERT #texts SELECT CAST(j.[key] AS int) + 1, j.value FROM OPENJSON(@json) AS j;
            """, JsonSerializer.Serialize(texts.Append(string.Empty).Append(null)));

        const string key = "5000000 + s.n";
        const string required = "ISNULL(s.t, N'')";
        const string first = "CASE WHEN s.n % 2 = 0 THEN s.t ELSE N'' END";
        const string second = "CASE WHEN s.n % 2 = 1 THEN s.t END";
        await FillAsync(connection, "calc.Methodology", "#texts", new() { ["Id"] = key, ["RowActivityFilter"] = "LEFT(s.t, 200)" });
        await FillAsync(connection, "calc.MethodologyVersion", "#texts", new() { ["Id"] = key, ["MethodologyId"] = key, ["ScriptText"] = "s.t" });
        await FillAsync(connection, "calc.MethodologyFormula", "#texts",
            new() { ["Id"] = key, ["MethodologyVersionId"] = key, ["Expression"] = required, ["ArgumentsCsv"] = "s.t" });
        await FillAsync(connection, "calc.CategoryRule", "#texts", new() { ["Id"] = key, ["MethodologyVersionId"] = key, ["Expression"] = required });
        await FillAsync(connection, "calc.MethodologyRule", "#texts", new() { ["Id"] = key, ["MethodologyVersionId"] = key, ["MatchJson"] = required });
        await FillAsync(connection, "calc.TestCase", "#texts",
            new() { ["Id"] = key, ["MethodologyVersionId"] = key, ["InputJson"] = $"ISNULL({first}, N'')", ["ExpectedJson"] = $"ISNULL({second}, N'')" });
        await FillAsync(connection, "cfg.FormulaDef", "#texts", new() { ["Id"] = key, ["Expression"] = required });
        await FillAsync(connection, "cfg.FormulaDependency", "#texts",
            new() { ["Id"] = key, ["FormulaDefId"] = $"CASE WHEN s.n % 2 = 0 THEN {key} END", ["FilterJson"] = "s.t" });
        await FillAsync(connection, "cfg.ValidationRule", "#texts", new() { ["Id"] = key, ["Expression"] = required });
        await FillAsync(connection, "cfg.PeriodAccessRuleDef", "#texts", new() { ["Id"] = key, ["ConditionExpr"] = "s.t" });
        await FillAsync(connection, "cfg.ColumnDef", "#texts", new() { ["Id"] = key, ["LookupFilter"] = "s.t" });
        await FillAsync(connection, "cfg.RowDef", "#texts", new() { ["Id"] = key, ["CellDefaultsJson"] = "s.t" });
        await FillAsync(connection, "cfg.CalculationBinding", "#texts", new() { ["Id"] = key, ["ColumnDefId"] = key, ["MatchJson"] = required });
        await FillAsync(connection, "cfg.TableRelationDef", "#texts",
            new() { ["Id"] = key, ["MatchJson"] = $"ISNULL({first}, N'')", ["MapJson"] = second });

        // The rules, drafts and profiles of two registries: a registry is not blocked by its own, so each has to be seen from another one.
        const string owner = "CASE WHEN s.n % 4 < 2 THEN 9054 ELSE 9055 END";
        await FillAsync(connection, "cfg.RegistryRuleDef", "#texts",
            new() { ["Id"] = key, ["RegistryDefId"] = owner, ["Expression"] = $"ISNULL({first}, N'')", ["ParametersJson"] = second });
        await FillAsync(connection, "cfg.RegistryImportProfile", "#texts", new() { ["Id"] = key, ["RegistryDefId"] = owner, ["SpecJson"] = required });

        // One draft per registry: the owners are extra registries, their texts are the same.
        await FillAsync(connection, "cfg.RegistryDef", "#texts", new() { ["Id"] = key, ["Code"] = "N'OWNER_' + CAST(s.n AS nvarchar(9))" });
        await FillAsync(connection, "cfg.RegistryDefinitionDraft", "#texts", new() { ["RegistryDefId"] = key, ["ContentJson"] = required });
        await FillAsync(connection, "cfg.PermitTypeDef", "#texts", new() { ["Id"] = key, ["DraftJson"] = "s.t" });
        await FillAsync(connection, "sec.RoleAssignment", "#texts", new() { ["Id"] = key, ["ScopeJson"] = "s.t" });
        await FillAsync(connection, "sys_ecr.SystemSetting", "#texts", new() { ["Key"] = "N'x' + CAST(s.n AS nvarchar(9))", ["Value"] = "s.t" });
        await FillAsync(connection, "doc.Project", "#texts", new() { ["Id"] = key, ["ExternalSettingsJson"] = "s.t" });
    }

    /// <summary>A connection to the database without constraints and triggers, with the procedure <c>#fill</c>.</summary>
    private async Task<SqlConnection> PrepareAsync()
    {
        var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, """
            DECLARE @off nvarchar(max) = N'';
            SELECT @off = @off + N'ALTER TABLE ' + t.name + N' NOCHECK CONSTRAINT ALL; DISABLE TRIGGER ALL ON ' + t.name + N';'
              FROM (SELECT QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) AS name
                      FROM sys.tables AS t JOIN sys.schemas AS s ON s.schema_id = t.schema_id
                     WHERE s.name IN (N'cfg', N'calc')
                        OR s.name + N'.' + t.name IN (N'doc.Project', N'sec.RoleAssignment', N'sys_ecr.SystemSetting')) AS t;
            EXEC (@off);
            """);

        // Required columns nobody named get a value by their type.
        await ExecuteAsync(connection, """
            CREATE PROCEDURE #fill @table nvarchar(200), @from nvarchar(max), @set nvarchar(max) AS
            BEGIN
                DECLARE @names nvarchar(max), @values nvarchar(max), @identity int, @sql nvarchar(max),
                        @id nvarchar(200) = (SELECT j.value FROM OPENJSON(@set) AS j WHERE j.[key] = N'Id');
                SELECT @names = STRING_AGG(CAST(QUOTENAME(c.name) AS nvarchar(max)), N','),
                       @identity = MAX(CAST(c.is_identity AS int)),
                       @values = STRING_AGG(CAST(COALESCE(j.value,
                           CASE WHEN ty.name = N'nvarchar' AND c.max_length = -1 THEN N'N''{"en":"x"}'''
                                WHEN u.IsUnique = 1 AND @id IS NOT NULL THEN N'N''x'' + CAST(' + @id COLLATE Latin1_General_BIN2 + N' AS nvarchar(11))'
                                WHEN ty.name IN (N'nvarchar', N'varchar') THEN N'N''x'' + CAST(s.n AS nvarchar(9))'
                                WHEN ty.name IN (N'datetime2', N'date') THEN N'''2026-01-01'''
                                WHEN ty.name = N'bit' THEN N'0' ELSE N'1' END) AS nvarchar(max)), N',')
                  FROM sys.columns AS c
                  JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
                  LEFT JOIN OPENJSON(@set) AS j ON j.[key] = c.name COLLATE Latin1_General_BIN2
                 -- The tests of the class share the database: a unique text is made of the id, or two tests write the same one.
                 CROSS APPLY (SELECT CASE WHEN ty.name = N'nvarchar' AND c.max_length >= 24 AND EXISTS (
                                     SELECT 1 FROM sys.index_columns AS ic JOIN sys.indexes AS i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
                                      WHERE ic.object_id = c.object_id AND ic.column_id = c.column_id AND ic.is_included_column = 0 AND i.is_unique = 1)
                                     THEN 1 ELSE 0 END AS IsUnique) AS u
                 WHERE c.object_id = OBJECT_ID(@table) AND c.is_computed = 0 AND c.generated_always_type = 0
                   AND (j.value IS NOT NULL
                        OR (c.is_nullable = 0 AND c.default_object_id = 0 AND c.is_identity = 0 AND ty.name <> N'timestamp'));
                SET @sql = N'INSERT ' + @table + N'(' + @names + N') SELECT ' + @values + N' FROM ' + @from + N' AS s;';
                IF @identity = 1 SET @sql = N'SET IDENTITY_INSERT ' + @table + N' ON;' + @sql + N'SET IDENTITY_INSERT ' + @table + N' OFF;';
                EXEC (@sql);
            END
            """);
        return connection;
    }

    private static async Task FillAsync(SqlConnection connection, string table, string from, Dictionary<string, string> values)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "EXEC #fill @table, @from, @set;";
        command.CommandTimeout = 300;
        command.Parameters.Add(new SqlParameter("@table", System.Data.SqlDbType.NVarChar, 200) { Value = table });
        command.Parameters.Add(new SqlParameter("@from", System.Data.SqlDbType.NVarChar, -1) { Value = from });
        command.Parameters.Add(new SqlParameter("@set", System.Data.SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(values) });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(SqlConnection connection, string text, string? json = null)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        if (json is not null)
        {
            command.Parameters.Add(new SqlParameter("@json", System.Data.SqlDbType.NVarChar, -1) { Value = json });
        }

        await command.ExecuteNonQueryAsync();
    }

    private EcrDbContext Context(params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(database.ConnectionString, sql => sql.CommandTimeout(300)).AddInterceptors(interceptors).Options);

    private static Task<long> CpuAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT CAST(cpu_time AS bigint) AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    /// <summary>The former search with the given patterns.</summary>
    private static async Task<List<RegistryTextSource>> ReferenceAsync(EcrDbContext db, int id, string like, string likeId)
    {
        var scripts = await (
                from v in db.MethodologyVersions.AsNoTracking()
                where v.ScriptText != null && EF.Functions.Like(v.ScriptText, like)
                join m in db.Methodologies.AsNoTracking() on v.MethodologyId equals m.Id
                orderby m.Code, v.Version
                select new { m.Code, v.Version, v.Status, v.ScriptText, v.NumericMode, m.Kind, v.Level })
            .ToListAsync();
        var rows = await db.Database.SqlQueryRaw<ReferenceRow>(
            ReferenceSql, new SqlParameter("@id", id), new SqlParameter("@like", like), new SqlParameter("@likeId", likeId)).ToListAsync();
        return
        [
            .. scripts.Select(s => new RegistryTextSource(
                $"methodology {s.Code} v{s.Version.ToString(CultureInfo.InvariantCulture)} ({s.Status}) script",
                s.ScriptText!,
                IsScript: true,
                s.NumericMode,
                IsLibrary: s.Kind == MethodologyKind.Library,
                IsModuleLevel: s.Level == CalculationLevel.Module)),
            .. rows.Where(r => r.Text is not null).Select(r => new RegistryTextSource(r.Location, r.Text!, IsScript: false)),
        ];
    }

    /// <summary>The statement of the former search, without the owner of the text.</summary>
    private const string ReferenceSql = """
        SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N'.' + f.Code AS Location, f.Expression AS Text
          FROM calc.MethodologyFormula AS f
          JOIN calc.MethodologyVersion AS v ON v.Id = f.MethodologyVersionId
          JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
         WHERE f.Expression LIKE @like
        UNION ALL
        SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N' category rule', c.Expression
          FROM calc.CategoryRule AS c
          JOIN calc.MethodologyVersion AS v ON v.Id = c.MethodologyVersionId
          JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
         WHERE c.Expression LIKE @like
        UNION ALL
        SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N' rule ' + r.Code, r.MatchJson
          FROM calc.MethodologyRule AS r
          JOIN calc.MethodologyVersion AS v ON v.Id = r.MethodologyVersionId
          JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
         WHERE r.MatchJson LIKE @like
        UNION ALL
        SELECT N'methodology ' + m.Code + N' row activity filter', m.RowActivityFilter
          FROM calc.Methodology AS m WHERE m.RowActivityFilter LIKE @like
        UNION ALL
        SELECT N'cfg.FormulaDef#' + CAST(f.Id AS nvarchar(20)), f.Expression
          FROM cfg.FormulaDef AS f
         WHERE f.Expression LIKE @like
        UNION ALL
        SELECT N'cfg.ValidationRule#' + CAST(v.Id AS nvarchar(20)), v.Expression FROM cfg.ValidationRule AS v WHERE v.Expression LIKE @like
        UNION ALL
        SELECT N'cfg.PeriodAccessRuleDef#' + CAST(p.Id AS nvarchar(20)), p.ConditionExpr FROM cfg.PeriodAccessRuleDef AS p WHERE p.ConditionExpr LIKE @like
        UNION ALL
        SELECT N'cfg.ColumnDef#' + CAST(c.Id AS nvarchar(20)) + N' lookup filter', c.LookupFilter FROM cfg.ColumnDef AS c WHERE c.LookupFilter LIKE @like
        UNION ALL
        SELECT N'cfg.CalculationBinding#' + CAST(b.Id AS nvarchar(20)), b.MatchJson FROM cfg.CalculationBinding AS b WHERE b.MatchJson LIKE @like
        UNION ALL
        SELECT N'cfg.TableRelationDef#' + CAST(t.Id AS nvarchar(20)), ISNULL(t.MatchJson, N'') + N' ' + ISNULL(t.MapJson, N'')
          FROM cfg.TableRelationDef AS t WHERE t.MatchJson LIKE @like OR t.MapJson LIKE @like
        UNION ALL
        SELECT N'registry ' + d.Code + N' rule ' + r.Code, ISNULL(r.Expression, N'') + N' ' + ISNULL(r.ParametersJson, N'')
          FROM cfg.RegistryRuleDef AS r JOIN cfg.RegistryDef AS d ON d.Id = r.RegistryDefId
         WHERE r.RegistryDefId <> @id AND (r.Expression LIKE @like OR r.ParametersJson LIKE @like OR r.ParametersJson LIKE @likeId)
        UNION ALL
        SELECT N'registry ' + d.Code + N' definition draft', x.ContentJson
          FROM cfg.RegistryDefinitionDraft AS x JOIN cfg.RegistryDef AS d ON d.Id = x.RegistryDefId
         WHERE x.RegistryDefId <> @id AND (x.ContentJson LIKE @like OR x.ContentJson LIKE @likeId)
        UNION ALL
        SELECT N'registry ' + d.Code + N' import profile ' + p.Code, p.SpecJson
          FROM cfg.RegistryImportProfile AS p JOIN cfg.RegistryDef AS d ON d.Id = p.RegistryDefId
         WHERE p.RegistryDefId <> @id AND (p.SpecJson LIKE @like OR p.SpecJson LIKE @likeId)
        UNION ALL
        SELECT N'permit type ' + t.Code + N' draft', t.DraftJson FROM cfg.PermitTypeDef AS t
         WHERE t.DraftJson LIKE @like OR t.DraftJson LIKE @likeId
        UNION ALL
        SELECT N'sec.RoleAssignment#' + CAST(a.Id AS nvarchar(20)) + N' scope', a.ScopeJson FROM sec.RoleAssignment AS a
         WHERE a.ScopeJson LIKE @like OR a.ScopeJson LIKE @likeId
        UNION ALL
        SELECT N'sys_ecr.SystemSetting ' + s.[Key], s.[Value] FROM sys_ecr.SystemSetting AS s
         WHERE s.[Value] LIKE @like OR s.[Value] LIKE @likeId
        UNION ALL
        SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N'.' + f.Code + N' arguments', f.ArgumentsCsv
          FROM calc.MethodologyFormula AS f
          JOIN calc.MethodologyVersion AS v ON v.Id = f.MethodologyVersionId
          JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
         WHERE f.ArgumentsCsv LIKE @like
        UNION ALL
        SELECT N'methodology ' + m.Code + N' v' + CAST(v.Version AS nvarchar(20)) + N' test case ' + c.Code,
               ISNULL(c.InputJson, N'') + N' ' + ISNULL(c.ExpectedJson, N'')
          FROM calc.TestCase AS c
          JOIN calc.MethodologyVersion AS v ON v.Id = c.MethodologyVersionId
          JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
         WHERE c.InputJson LIKE @like OR c.ExpectedJson LIKE @like OR c.InputJson LIKE @likeId OR c.ExpectedJson LIKE @likeId
        UNION ALL
        SELECT N'cfg.RowDef#' + CAST(r.Id AS nvarchar(20)) + N' cell defaults', r.CellDefaultsJson FROM cfg.RowDef AS r
         WHERE r.CellDefaultsJson LIKE @like OR r.CellDefaultsJson LIKE @likeId
        UNION ALL
        SELECT N'cfg.FormulaDependency#' + CAST(d.Id AS nvarchar(20)) + N' filter', d.FilterJson
          FROM cfg.FormulaDependency AS d
          LEFT JOIN cfg.FormulaDef AS f ON f.Id = d.FormulaDefId
         WHERE d.FilterJson LIKE @like OR d.FilterJson LIKE @likeId
        UNION ALL
        SELECT N'project ' + p.Code + N' external settings', p.ExternalSettingsJson FROM doc.Project AS p
         WHERE p.ExternalSettingsJson LIKE @like OR p.ExternalSettingsJson LIKE @likeId
        """;

    private sealed class ReferenceRow
    {
        public string Location { get; set; } = null!;

        public string? Text { get; set; }
    }

    private sealed class CountCommands : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
