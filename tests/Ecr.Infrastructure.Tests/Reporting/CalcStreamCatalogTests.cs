// tests/Ecr.Infrastructure.Tests/Reporting/CalcStreamCatalogTests.cs
using System.Data;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// calc-pi-2b (integ-calc-pi-2 AC-S): <c>tools/calc-streams/apply-streams.sql</c> застосовує каталог потоків ідемпотентно за
/// кодом — новий потік додає, наявний (зокрема старий суб'єкт без потоку, як живі 11–15) переводить у потік зі збереженням
/// <c>SourceQuery</c>, повтор того самого каталогу нічого не змінює, а потік без джерела/методології пропускає з причиною.
/// </summary>
/// <remarks>
/// Каталог — <c>tools/calc-streams/example/streams.json</c> (вигаданий; справжній — поза git) з кодами, суфіксованими на
/// прогін. Мутації (докази): MERGE без збігу за <c>Code</c> (завжди INSERT) — другий прогін падає на унікальному коді;
/// порівняння «до/після» завжди «Updated» — червоніє «Unchanged».
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcStreamCatalogTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-S")]
    public async Task Каталог_потоків_застосовується_за_кодом_ідемпотентно_і_переводить_старий_суб_єкт_у_потік()
    {
        var catalog = await ArrangeAsync();

        var first = await ApplyAsync(catalog);
        Assert.Equal("Inserted", first[Code("EX_EVENTS")].Action);
        Assert.Equal("Updated", first[Code("EX_UNITS")].Action);   // старий суб'єкт із тим самим кодом
        Assert.Contains("Created", first[Code("EX_EVENTS")].Message, StringComparison.Ordinal);
        Assert.Equal("Inserted", first[Code("EX_LIMITS")].Action);   // довідковий потік (без методології) — після міграції CalcSubjectReferenceStreams

        await using (var db = Context())
        {
            Assert.Null((await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Code("EX_LIMITS"))).MethodologyId);
            var units = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Code("EX_UNITS"));
            Assert.Equal("SELECT 1 AS Legacy", units.SourceQuery);   // старий шлях не затерто
            Assert.NotNull(units.SourceEntityId);
            Assert.Equal(CalcSubjectUnpackKind.SplitSlots, units.UnpackKind);
            Assert.Equal("EFID;Unit", units.RowKeyColumns);
            Assert.Equal(3, await db.CalcSubjectSlots.CountAsync(x => x.CalcSubjectId == units.Id));

            var events = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Code("EX_EVENTS"));
            Assert.Equal(string.Empty, events.SourceQuery);
            var rules = await db.CalcSubjectPermitRules.AsNoTracking().Where(x => x.CalcSubjectId == events.Id)
                .OrderBy(x => x.Ordinal).Select(x => new { x.Op, x.Value, x.PermitFlagField }).ToListAsync();
            Assert.Equal(
                [new { Op = CalcSubjectRuleOp.StartsWith, Value = (string?)"North", PermitFlagField = "Form_N" },
                 new { Op = CalcSubjectRuleOp.StartsWith, Value = (string?)"South", PermitFlagField = "Form_S" }],
                rules);
            var columns = await db.CalcSubjectViewColumns.AsNoTracking().Where(x => x.CalcSubjectId == events.Id)
                .OrderBy(x => x.Ordinal).Select(x => x.ColumnName).ToListAsync();
            Assert.Equal(["Category", "StartTime", "Volume", "E_CO2", "Permit"], columns);
        }

        // Повтор того самого каталогу — нічого не змінено.
        var second = await ApplyAsync(catalog);
        Assert.Equal("Unchanged", second[Code("EX_EVENTS")].Action);
        Assert.Equal("Unchanged", second[Code("EX_UNITS")].Action);

        // Зміна в каталозі (друге правило дозволу прибрано) — Updated, частини замінено цілком.
        var changed = catalog.Replace(
            ",\n        { \"op\": \"StartsWith\", \"value\": \"South\", \"flag\": \"Form_S\" }", string.Empty, StringComparison.Ordinal);
        Assert.NotEqual(catalog, changed);
        var third = await ApplyAsync(changed);
        Assert.Equal("Updated", third[Code("EX_EVENTS")].Action);
        Assert.Equal("Unchanged", third[Code("EX_UNITS")].Action);
        await using (var db = Context())
        {
            var id = await db.CalcSubjects.Where(s => s.Code == Code("EX_EVENTS")).Select(s => s.Id).SingleAsync();
            Assert.Equal(1, await db.CalcSubjectPermitRules.CountAsync(x => x.CalcSubjectId == id));
            Assert.Equal(1, await db.CalcSubjects.CountAsync(s => s.Code == Code("EX_EVENTS")));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-S")]
    public async Task Потік_із_невідомою_операцією_видом_чи_методологією_правила_пропускається_з_причиною_решта_застосовується()
    {
        _ = await ArrangeAsync();
        string Stream(string code, string parts) => $$"""
            { "code": "{{Code(code)}}", "dataSource": "{{Code("EX_PI")}}", "sourceEntity": "Example_Events_V",
              "methodology": "{{Code("EX_EVENTS_M")}}", "grain": "Event", "keyColumns": ["EFID"], "eventIdColumn": "EFID", {{parts}} }
            """;
        var catalog = $$"""
            { "streams": [
              {{Stream("BAD_RULE_M", "\"rowMethodologies\": [ { \"column\": \"Fluid\", \"op\": \"Equals\", \"value\": \"N2\", \"methodology\": \"NO_SUCH_M\" } ]")}},
              {{Stream("BAD_OP", "\"permitRules\": [ { \"op\": \"Like\", \"value\": \"A\", \"flag\": \"Form_A\" } ]")}},
              {{Stream("BAD_KIND", "\"viewColumns\": [ { \"kind\": \"Formula\", \"source\": \"X\" } ]")}},
              {{Stream("GOOD", "\"permitRules\": [ { \"op\": \"Any\", \"flag\": \"Form_A\" } ]")}}
            ] }
            """;

        var result = await ApplyAsync(catalog);

        Assert.Equal(("Skipped", "rowMethodologies[0]: methodology NO_SUCH_M not found"), result[Code("BAD_RULE_M")]);
        Assert.Equal(("Skipped", "permitRules[0]: op Like is unknown"), result[Code("BAD_OP")]);
        Assert.Equal(("Skipped", "viewColumns[0]: kind Formula is unknown"), result[Code("BAD_KIND")]);
        Assert.Equal("Inserted", result[Code("GOOD")].Action);
        await using var db = Context();
        Assert.Equal(0, await db.CalcSubjects.CountAsync(s => s.Code.StartsWith("BAD_") && s.Code.EndsWith(_tag)));
    }

    private string Code(string code) => $"{code}_{_tag}";

    private async Task<string> ArrangeAsync()
    {
        int methodologyId;
        await using (var db = Context())
        {
            var source = new DataSource(EcrCode.Create("EX_PI_" + _tag), Name("pi"), ExternalTransport.Sql, "sql://test", "secret-" + _tag);
            db.DataSources.Add(source);
            var methodology = new Methodology(EcrCode.Create("EX_EVENTS_M_" + _tag), Name("m"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            foreach (var view in new[] { "Example_Events_V", "Example_Units_V", "Example_Limits_V" })
            {
                db.SourceEntities.Add(new SourceEntity(source.Id, view, RegistrySourceKind.External, SourceEntityKind.TemplateView));
            }

            // Старий суб'єкт (без потоку) з кодом із каталогу — як живі FLERT_* 11–15.
            db.CalcSubjects.Add(new CalcSubject(
                Code("EX_UNITS"), "legacy", source.Id, "SELECT 1 AS Legacy", "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event, null));
            await db.SaveChangesAsync();
            methodologyId = methodology.Id;
        }

        Assert.True(methodologyId > 0);
        var text = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tools", "calc-streams", "example", "streams.json"));
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (var code in new[] { "EX_PI", "EX_EVENTS_M", "EX_EVENTS", "EX_UNITS", "EX_LIMITS" })
        {
            text = text.Replace($"\"{code}\"", $"\"{Code(code)}\"", StringComparison.Ordinal);
        }

        return text;
    }

    private async Task<Dictionary<string, (string Action, string Message)>> ApplyAsync(string catalog)
    {
        var script = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tools", "calc-streams", "apply-streams.sql"));
        var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = script;
        command.CommandTimeout = 120;
        command.Parameters.Add(new SqlParameter("@Catalog", SqlDbType.NVarChar, -1) { Value = catalog });
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = (reader.GetString(2), reader.IsDBNull(3) ? string.Empty : reader.GetString(3));
        }

        return result;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Корінь репозиторію (Ecr.sln) не знайдено.");
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
