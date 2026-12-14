using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ no-hardcode-templates PR1 (AC-1): одноразове заповнення міграції NH01 на справжній базі — назви для розрахунків і
/// запасні імена ставляться рядкам шаблону-джерела (і в ОПУБЛІКОВАНІЙ версії: тригер незмінності їх пропускає), рядки інших
/// шаблонів не чіпаються, повторний прогін нічого не змінює; проєкт золотих тестів стає «не джерелом».
/// </summary>
/// <remarks>
/// Код шаблону й проєкту в SQL підмінено на код тестового (спільна тестова база: справжній HSE400 інших тестів не чіпаємо).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Acceptance", "AC-1")]
public sealed class NH01ExportNamesDataTests(SqlServerFixture sql)
{
    private const string Table = "FG_HMB";

    private static readonly string[] Keys = ["Density", "F_C6_C10_mass", "F_C6_1_mass", "F_EMercaptanV2_mass", "F_Unknown"];

    [Fact]
    public async Task Заповнення_ставить_назви_рядкам_шаблону_джерела_і_лише_їм_повторно_без_змін()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(209601, columnCount: 1, rowCount: 1);
        var other = await builder.BuildAsync(209601, columnCount: 1, rowCount: 1);

        await using var db = builder.CreateContext();
        var sourceTable = await AddTableAsync(db, source.SheetDefId);
        var otherTable = await AddTableAsync(db, other.SheetDefId);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = CreatedByUserId WHERE Id IN ({source.TemplateVersionId}, {other.TemplateVersionId})");

        var code = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        var fill = Scoped(NH01ExportNamesData.RowExportNames, "N'HSE400'", $"N'{code}'");

        await db.Database.ExecuteSqlRawAsync(fill);
        var first = await ReadAsync(db, sourceTable);
        await db.Database.ExecuteSqlRawAsync(fill);
        var second = await ReadAsync(db, sourceTable);

        Assert.Equal(
            [
                "Density|<null>|<null>",
                "F_C6_C10_mass|C6_C10_mass|{\"C6_C10_mass\":1}",
                "F_C6_1_mass|C6_1_mass|{\"C6_C10_mass\":2}",
                "F_EMercaptanV2_mass|EMercaptanV2_mass|{\"EMercaptan_mass\":1}",
                "F_Unknown|<null>|<null>",
            ],
            first);
        Assert.Equal(first, second);
        Assert.All(await ReadAsync(db, otherTable), line => Assert.EndsWith("|<null>|<null>", line, StringComparison.Ordinal));

        // Типізоване читання тим самим кодом, що в продакшні.
        var row = await db.RowDefs.AsNoTracking().SingleAsync(r => r.TableDefId == sourceTable && r.RowKeyValue == "F_C6_1_mass");
        Assert.Equal(2, row.ExportAliases["C6_C10_mass"]);
    }

    [Fact]
    public async Task Заповнення_позначає_проєкт_золотих_тестів_не_джерелом()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var gold = await builder.BuildAsync(209601, columnCount: 1, rowCount: 1);
        var other = await builder.BuildAsync(209601, columnCount: 1, rowCount: 1);

        await using var db = builder.CreateContext();
        var code = await db.Projects.Where(p => p.Id == gold.ProjectId).Select(p => p.Code).SingleAsync();
        await db.Database.ExecuteSqlRawAsync(Scoped(NH01ExportNamesData.GoldProject, "N'HSE400_GOLD'", $"N'{code}'"));

        var flags = await db.Projects.AsNoTracking()
            .Where(p => p.Id == gold.ProjectId || p.Id == other.ProjectId)
            .ToDictionaryAsync(p => p.Id, p => p.ExcludeFromSources);
        Assert.True(flags[gold.ProjectId]);
        Assert.False(flags[other.ProjectId]);
    }

    /// <summary>
    /// ✎ L-огляд #1206 (LOW): заповнення довідників ставить політику видалення й системну роль за кодом; довідник поза
    /// переліком лишається звичайним. Мутація: прибрати SET SystemRole чи переплутати політику — червоне.
    /// </summary>
    [Fact]
    public async Task Заповнення_ставить_довідникам_політику_видалення_і_системну_роль()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var system = new RegistryDef(EcrCode.Create($"NH01S_{tag}"), Name("system"), isTemporal: false);
        var retired = new RegistryDef(EcrCode.Create($"NH01R_{tag}"), Name("retired"), isTemporal: false);
        var other = new RegistryDef(EcrCode.Create($"NH01O_{tag}"), Name("other"), isTemporal: false);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        db.RegistryDefs.AddRange(system, retired, other);
        await db.SaveChangesAsync();

        var fill = NH01ExportNamesData.Registries;
        var sqlText = Scoped(Scoped(fill, "N'STREAM'", $"N'{system.Code}'", wrap: false),
            "N'LAND_HSE400_COMPOSITION'", $"N'{retired.Code}'");
        await db.Database.ExecuteSqlRawAsync(sqlText);
        await db.Database.ExecuteSqlRawAsync(sqlText);

        var rows = await db.RegistryDefs.AsNoTracking()
            .Where(d => d.Id == system.Id || d.Id == retired.Id || d.Id == other.Id)
            .ToDictionaryAsync(d => d.Id, d => (d.DeletionPolicy, d.SystemRole));
        Assert.Equal((RegistryDeletionPolicy.Protected, "gas.stream"), rows[system.Id]);
        Assert.Equal((RegistryDeletionPolicy.Retired, (string?)null), rows[retired.Id]);
        Assert.Equal((RegistryDeletionPolicy.Normal, (string?)null), rows[other.Id]);
    }

    private static string Scoped(string sqlText, string literal, string replacement, bool wrap = true)
    {
        Assert.Equal(1, sqlText.Split(literal).Length - 1);
        if (!wrap)
        {
            return sqlText.Replace(literal, replacement, StringComparison.Ordinal);
        }

        // ExecuteSqlRaw читає «{n}» як параметр — дужки JSON подвоюємо (сама міграція йде сирим SQL).
        // Та сама форма EXEC(N'…'), що йде в міграцію (ідемпотентний скрипт).
        return NH01ExportNamesData.Deferred(sqlText.Replace(literal, replacement, StringComparison.Ordinal))
            .Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);
    }

    private static async Task<int> AddTableAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, int sheetDefId)
    {
        var table = new TableDef(sheetDefId, EcrCode.Create(Table), Name(Table), 50, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        for (var i = 0; i < Keys.Length; i++)
        {
            db.RowDefs.Add(new RowDef(table.Id, RowKey.Create(Keys[i]), i + 1, Name(Keys[i]), RowKind.Item));
        }

        await db.SaveChangesAsync();
        return table.Id;
    }

    private static async Task<List<string>> ReadAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, int tableDefId)
        => (await db.RowDefs.AsNoTracking()
                .Where(r => r.TableDefId == tableDefId)
                .OrderBy(r => r.Ordinal)
                .Select(r => new { r.RowKeyValue, r.ExportName, r.ExportAliasesJson })
                .ToListAsync())
            .Select(r => $"{r.RowKeyValue}|{r.ExportName ?? "<null>"}|{r.ExportAliasesJson ?? "<null>"}")
            .ToList();

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
