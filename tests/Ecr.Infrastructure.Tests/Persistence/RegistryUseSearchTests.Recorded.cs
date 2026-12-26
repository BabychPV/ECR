using System.Globalization;
using System.Text.Json;
using Ecr.Application.Registries.Deletion;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-registry-where-used: the uses of a published script are saved (<c>cfg.RegistryUse</c>), so its text is read only where a use of the
/// registry is saved. Where no complete record is proven - a draft, a version the completion could not read, a completion that has not
/// finished - the text is searched as before.
/// </summary>
public sealed partial class RegistryUseSearchTests
{
    /// <summary>
    /// Every text around every registry as a published script with its record, as one that could not be read, as a draft and as the leftover
    /// script of a version calculated by formulas: the answer is the one of all texts.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-registry-where-used")]
    public async Task Scripts_with_a_record_give_the_same_uses_as_a_search_of_their_texts()
    {
        await using var connection = await PrepareAsync();
        await ExecuteAsync(connection, """
            CREATE TABLE #registries (n int NOT NULL PRIMARY KEY, code nvarchar(64) NOT NULL);
            CREATE TABLE #texts (n int NOT NULL PRIMARY KEY, t nvarchar(max) NULL);
            """);
        await ExecuteAsync(connection, """
            INSERT #registries SELECT r.id, r.code FROM OPENJSON(@json) WITH (id int '$.Id', code nvarchar(64) '$.Code') AS r
             WHERE NOT EXISTS (SELECT 1 FROM cfg.RegistryDef AS d WHERE d.Id = r.id);
            """, JsonSerializer.Serialize(Registries.Select(r => new { r.Id, r.Code })));
        await FillAsync(connection, "cfg.RegistryDef", "#registries", new() { ["Id"] = "s.n", ["Code"] = "s.code" });
        var texts = Registries.SelectMany(r => Variants(r.Id, r.Code)).Distinct(StringComparer.Ordinal).ToList();
        await ExecuteAsync(connection, "INSERT #texts SELECT CAST(j.[key] AS int) + 1, j.value FROM OPENJSON(@json) AS j;", JsonSerializer.Serialize(texts));
        foreach (var (first, status, engine) in new[] { (8_000_000, 1, 1), (8_100_000, 2, 1), (8_200_000, 0, 1), (8_300_000, 1, 0) })
        {
            var id = $"{first.ToString(CultureInfo.InvariantCulture)} + s.n";
            await FillAsync(connection, "calc.Methodology", "#texts", new() { ["Id"] = id });
            await FillAsync(connection, "calc.MethodologyVersion", "#texts", new()
            {
                ["Id"] = id,
                ["MethodologyId"] = id,
                ["ScriptText"] = "s.t",
                ["Status"] = status.ToString(CultureInfo.InvariantCulture),
                ["Engine"] = engine.ToString(CultureInfo.InvariantCulture),
            });
        }

        await using var db = Context();
        var unread = await RecordAsync(connection, db);
        Assert.NotEmpty(unread);
        try
        {
            await SaveStateAsync(db, new RegistryUseCompletionState
            {
                Revision = RegistryUseCompletionBackfill.CurrentRevision,
                Done = true,
                Methodologies = new() { Failed = [.. unread.Where(v => v % 3 == 0)], GivenUp = unread.Where(v => v % 3 == 1).ToDictionary(v => v, _ => "x") },
                Libraries = new() { Failed = [.. unread.Where(v => v % 3 == 2)] },
            });

            foreach (var registry in Registries)
            {
                var facts = await new RegistryDeletionStore(db).ReadFactsAsync(registry.Code, lockForChange: false, CancellationToken.None);
                Assert.NotNull(facts);
                var now = Recognised(facts, facts.Texts);
                Assert.Equal(Recognised(facts, await ReferenceAsync(db, registry.Id, "%", "%")), now);
                Assert.Contains(now, u => u.StartsWith(RegistryDeletionHandler.ScriptKind, StringComparison.Ordinal));
            }
        }
        finally
        {
            await ForgetStateAsync(db);

            // The search of every source counts the places by name, and the name holds the status of the version: no drafts or retired ones stay.
            await ExecuteAsync(connection, """
                DELETE cfg.RegistryUse WHERE SourceKind = 1;
                DELETE calc.MethodologyVersion WHERE Id BETWEEN 8000000 AND 8399999;
                DELETE calc.Methodology WHERE Id BETWEEN 8000000 AND 8399999;
                """);
        }
    }

    /// <summary>A use that only the text of a script shows is found as long as the record of the version is not proven complete.</summary>
    /// <param name="state">What is known about the completion of the records.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-registry-where-used")]
    [InlineData("none")]
    [InlineData("damaged")]
    [InlineData("not finished")]
    [InlineData("another revision")]
    [InlineData("the version failed")]
    [InlineData("the library was given up")]
    [InlineData("the deletion itself")]
    public async Task A_use_that_only_the_text_shows_is_not_lost(string state)
    {
        await using var connection = await PrepareAsync();
        const int registry = 9300;
        const int version = 8_400_001;
        await ExecuteAsync(connection, "DELETE cfg.RegistryUse WHERE RegistryDefId = 9300; DELETE calc.MethodologyVersion WHERE Id = 8400001; DELETE calc.Methodology WHERE Id = 8400001; DELETE cfg.RegistryDef WHERE Id = 9300;");
        await FillAsync(connection, "cfg.RegistryDef", "(SELECT 1 AS n)", new() { ["Id"] = "9300", ["Code"] = "N'ONLY_TEXT'" });
        await FillAsync(connection, "calc.Methodology", "(SELECT 1 AS n)", new() { ["Id"] = "8400001", ["Code"] = "N'ONLY_TEXT_M'" });
        await FillAsync(connection, "calc.MethodologyVersion", "(SELECT 1 AS n)", new()
        {
            ["Id"] = "8400001",
            ["MethodologyId"] = "8400001",
            ["Engine"] = "1", // Script: of a version that calculates by formulas the text is searched in every state, and the test would prove nothing.
            ["ScriptText"] = "N'rows from T1;' + NCHAR(10) + N'var x = REGFIND(\"ONLY_TEXT\", \"k\", row.A);'",
        });
        await using var db = Context();
        var known = new RegistryUseCompletionState { Revision = RegistryUseCompletionBackfill.CurrentRevision, Done = true };
        switch (state)
        {
            case "not finished": known.Done = false; break;
            case "another revision": known.Revision--; break;
            case "the version failed": known.Methodologies.Failed.Add(version); break;
            case "the library was given up": known.Libraries.GivenUp[version] = "x"; break;
            default: break;
        }

        try
        {
            await ForgetStateAsync(db);
            if (state != "none")
            {
                await SaveStateAsync(db, known);
            }

            if (state == "damaged")
            {
                await db.Database.ExecuteSqlAsync($"UPDATE sys_ecr.SystemSetting SET Value = N'not json' WHERE [Key] = {RegistryUseCompletionState.Key}");
            }

            // The deletion searches every text even where the records are complete: a script published while the registry was being created has none.
            await using var transaction = await db.Database.BeginTransactionAsync();
            var facts = await new RegistryDeletionStore(db)
                .ReadFactsAsync("ONLY_TEXT", lockForChange: state == "the deletion itself", CancellationToken.None);
            await transaction.RollbackAsync();
            Assert.Equal(registry, facts!.RegistryDefId);
            var use = Assert.Single(RegistryDeletionHandler.Blockers(facts), b => b.Kind == RegistryDeletionHandler.ScriptKind);
            Assert.StartsWith("methodology ONLY_TEXT_M ", use.Location, StringComparison.Ordinal);
        }
        finally
        {
            await ForgetStateAsync(db);
        }
    }

    /// <summary>
    /// 200 published scripts of 60 KB whose record is complete and names another registry: their texts are not read. The same scripts
    /// without the record are searched, and that is what every opening of the page and every check before a deletion paid.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-registry-where-used")]
    public async Task Texts_of_scripts_with_a_record_are_not_read()
    {
        const int Scripts = 200;
        await using var connection = await PrepareAsync();
        await FillAsync(connection, "cfg.RegistryDef", "(SELECT 1 AS n)", new() { ["Id"] = "9400", ["Code"] = "N'NOT_READ'" });
        var from = $"(SELECT TOP ({Scripts}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS n FROM sys.all_columns)";
        await FillAsync(connection, "calc.Methodology", from, new() { ["Id"] = "8600000 + s.n" });
        await FillAsync(connection, "calc.MethodologyVersion", from, new()
        {
            ["Id"] = "8600000 + s.n",
            ["MethodologyId"] = "8600000 + s.n",
            ["Engine"] = "1", // Script: the script left in a version that calculates by formulas has no record and is always searched.
            ["ScriptText"] = "REPLICATE(CAST(N'var x = row.Volume * row.Density / 1000; // emission of the source' + NCHAR(10) AS nvarchar(max)), 450)",
        });

        var commands = new CountCommands();
        await using var db = Context(commands);
        await db.Database.OpenConnectionAsync();
        try
        {
            var (searchedCommands, searchedPages, searchedCpu) = await MeasureAsync(done: false);
            var (commandsNow, pages, cpu) = await MeasureAsync(done: true);
            var numbers = $"searched: {searchedPages} pages, {searchedCpu} ms, {searchedCommands} commands; with the record: {pages} pages, {cpu} ms, {commandsNow} commands";
            output.WriteLine(numbers);

            // 60 KB are at least 7 pages of 8 KB. Red once with 61189 pages against 61186: the ids stood in an IN list, and over some tens of them
            // the server compares the texts of all versions before it looks at the ids (620 such scripts: 46060 pages for 620 ids, 45949 for 420).
            Assert.True(searchedPages - pages >= Scripts * 7, numbers);
            Assert.Equal(searchedCommands, commandsNow);
        }
        finally
        {
            await ForgetStateAsync(db);
        }

        async Task<(int Commands, long Pages, long Cpu)> MeasureAsync(bool done)
        {
            await SaveStateAsync(db, new RegistryUseCompletionState { Revision = RegistryUseCompletionBackfill.CurrentRevision, Done = done });
            (int, long, long) least = (0, long.MaxValue, long.MaxValue);
            for (var run = 0; run < 3; run++)
            {
                var (startPages, startCpu) = (await PagesAsync(db), await CpuAsync(db));
                commands.Count = 0;
                await new RegistryDeletionStore(db).ReadFactsAsync("NOT_READ", lockForChange: false, CancellationToken.None);
                least = (commands.Count, Math.Min(least.Item2, await PagesAsync(db) - startPages), Math.Min(least.Item3, await CpuAsync(db) - startCpu));
            }

            return least;
        }
    }

    private static Task<long> PagesAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    /// <summary>Saves the uses of every published script as its publication does; the versions whose script does not compile come back.</summary>
    private static async Task<List<int>> RecordAsync(SqlConnection connection, EcrDbContext db)
    {
        var registries = await db.RegistryDefs.AsNoTracking().Select(r => new { r.Id, r.Code }).ToListAsync();
        var byCode = registries.ToLookup(r => r.Code, r => r.Id, StringComparer.OrdinalIgnoreCase);
        var scripts = await (
                from v in db.MethodologyVersions.AsNoTracking()
                where v.ScriptText != null && v.Status != TemplateVersionStatus.Draft && v.Engine == MethodologyEngine.Script
                join m in db.Methodologies.AsNoTracking() on v.MethodologyId equals m.Id
                select new { v.Id, v.ScriptText, v.NumericMode, m.Kind, v.Level })
            .ToListAsync();
        var uses = new List<object>();
        var unread = new List<int>();
        foreach (var group in scripts.GroupBy(s => (s.ScriptText, s.NumericMode, s.Kind, s.Level)))
        {
            var compiled = ScriptCompiler.Compile(group.Key.ScriptText!, new ScriptCompileOptions(
                group.Key.NumericMode, group.Key.Kind == MethodologyKind.Library, IsModuleLevel: group.Key.Level == CalculationLevel.Module)).Script;
            foreach (var version in group)
            {
                if (compiled is null)
                {
                    unread.Add(version.Id);
                }

                uses.AddRange((compiled?.RegistryCodes ?? []).SelectMany(c => byCode[c]).Distinct().Select(r => (object)new { v = version.Id, r }));
            }
        }

        await ExecuteAsync(connection, """
            INSERT cfg.RegistryUse (SourceKind, SourceId, FormulaCode, RegistryDefId)
            SELECT 1, u.v, N'script', u.r FROM OPENJSON(@json) WITH (v int, r int) AS u;
            """, JsonSerializer.Serialize(uses));
        return unread;
    }

    private static Task SaveStateAsync(EcrDbContext db, RegistryUseCompletionState state)
        => state.SaveAsync(db, RegistryUseCompletionState.Key, CancellationToken.None);

    private static Task<int> ForgetStateAsync(EcrDbContext db)
        => db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {RegistryUseCompletionState.Key}");
}
