using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ P-1130-HSE400-PROJ (людина 30.11: «представлення в SSRS мають мати поле проект»): ВСІ вісім довідкових вʼюх
/// <c>rpt.*</c> віддають <c>ProjectId</c>/<c>ProjectCode</c>, і SQL справді виконується в розгорнутій базі.
/// Шаблон, привʼязаний до двох проєктів, дає два рядки; без проєкту — один із NULL; методологія — через привʼязку до таблиці.
/// </summary>
/// <remarks>
/// МУТАЦІЙНИЙ ДОКАЗ (збірка ОК): у <c>rpt.v_TemplateColumn</c> замінити <c>pr.Id AS ProjectId</c> на <c>CAST(NULL AS int)</c> —
/// тест червоніє (немає рядків проєктів).
/// </remarks>
[Collection("SqlServer")]
public sealed class RptProjectFieldTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-10.4")]
    public async Task Усі_вісім_довідкових_вʼюх_віддають_поле_проєкту_і_привʼязки_правильні()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        var b = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        var c = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        var tag = Guid.NewGuid().ToString("N")[..8];

        int attachedVersionId;
        int unboundVersionId;
        await using (var db = builder.CreateContext())
        {
            // Шаблон A: проєкт A (власна версія) + проєкт B (перепризначено) = 2 проєкти. Шаблон B: жодного проєкту.
            // Шаблон C: проєкт C (власна версія) + проєкт A через doc.ProjectTemplateVersion = 2 проєкти.
            await db.Database.ExecuteSqlAsync($"""
                UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = {Now}, PublishedByUserId = 1
                 WHERE Id IN ({a.TemplateVersionId}, {b.TemplateVersionId}, {c.TemplateVersionId});
                INSERT INTO doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId)
                VALUES ({a.ProjectId}, {a.TemplateId}, {a.TemplateVersionId}), ({c.ProjectId}, {c.TemplateId}, {c.TemplateVersionId});
                INSERT INTO doc.ProjectTemplateVersion (ProjectId, FromPeriodKey, TemplateVersionId, TemplateId)
                VALUES ({b.ProjectId}, 202601, {a.TemplateVersionId}, {a.TemplateId}),
                       ({a.ProjectId}, 202601, {c.TemplateVersionId}, {c.TemplateId});
                """);

            var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            var attached = new Methodology(
                EcrCode.Create($"RPF_A{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "bound" }));
            var unbound = new Methodology(
                EcrCode.Create($"RPF_U{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "unbound" }));
            db.Methodologies.AddRange(attached, unbound);
            await db.SaveChangesAsync();

            var v1 = new MethodologyVersion(attached.Id, "1.0", CalculationLevel.Configuration, 1, Now);
            var v2 = new MethodologyVersion(unbound.Id, "1.0", CalculationLevel.Configuration, 1, Now);
            db.MethodologyVersions.AddRange(v1, v2);
            await db.SaveChangesAsync();
            attachedVersionId = v1.Id;
            unboundVersionId = v2.Id;

            var emptyJson = "{}";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO calc.MethodologyOutput (MethodologyVersionId, Code, UnitId, Ordinal, IsPerSubstance)
                VALUES ({v1.Id}, N'OUT', {unitId}, 1, 0), ({v2.Id}, N'OUT', {unitId}, 1, 0);
                INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
                VALUES ({a.TableDefId}, {a.ColumnDefIds[0]}, {attached.Id}, N'OUT', {emptyJson}, 1);
                """);
        }

        var expectedA = new List<int?> { a.ProjectId, b.ProjectId }.Order().ToList();
        var expectedC = new List<int?> { a.ProjectId, c.ProjectId }.Order().ToList();

        Assert.Equal(expectedA, await ProjectsAsync($"SELECT ProjectId FROM rpt.v_TemplateColumn WHERE TemplateCode = (SELECT Code FROM cfg.Template WHERE Id = {a.TemplateId})"));
        Assert.Equal(expectedC, await ProjectsAsync($"SELECT ProjectId FROM rpt.v_TemplateColumn WHERE TemplateCode = (SELECT Code FROM cfg.Template WHERE Id = {c.TemplateId})"));
        Assert.Equal(new List<int?> { null }, await ProjectsAsync($"SELECT ProjectId FROM rpt.v_TemplateColumn WHERE TemplateCode = (SELECT Code FROM cfg.Template WHERE Id = {b.TemplateId})"));
        Assert.Equal(2, await ScalarAsync($"SELECT COUNT(*) FROM rpt.v_TemplateColumn WHERE TemplateCode = (SELECT Code FROM cfg.Template WHERE Id = {a.TemplateId}) AND ProjectCode IS NOT NULL"));

        // Методологія: привʼязка до таблиці шаблону A → проєкти A і B; без привʼязки → один рядок із NULL.
        Assert.Equal(expectedA, await ProjectsAsync($"SELECT ProjectId FROM rpt.v_MethodologyVersion WHERE MethodologyVersionId = {attachedVersionId}"));
        Assert.Equal(expectedA, await ProjectsAsync($"SELECT ProjectId FROM rpt.v_MethodologyOutput WHERE MethodologyVersionId = {attachedVersionId}"));
        Assert.Equal(new List<int?> { null }, await ProjectsAsync($"SELECT ProjectId FROM rpt.v_MethodologyVersion WHERE MethodologyVersionId = {unboundVersionId}"));
        Assert.Equal(new List<int?> { null }, await ProjectsAsync($"SELECT ProjectId FROM rpt.v_MethodologyOutput WHERE MethodologyVersionId = {unboundVersionId}"));

        // Усі вісім вʼюх виконуються й мають обидві колонки; спільні каталоги — завжди NULL.
        foreach (var view in new[] { "v_MethodologyOutput", "v_MethodologyVersion", "v_Permit", "v_PermitAirSource",
                     "v_PermitAirSourceSubstance", "v_RegistryEntry", "v_TemplateColumn", "v_Unit" })
        {
            await ScalarAsync($"SELECT COUNT(*) FROM rpt.{view} WHERE ProjectId IS NOT NULL AND ProjectCode IS NULL");
        }

        foreach (var view in new[] { "v_Permit", "v_PermitAirSource", "v_PermitAirSourceSubstance", "v_RegistryEntry", "v_Unit" })
        {
            Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM rpt.{view} WHERE ProjectId IS NOT NULL OR ProjectCode IS NOT NULL"));
        }
    }

    private async Task<List<int?>> ProjectsAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query + " ORDER BY ProjectId";
        var result = new List<int?>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(reader.IsDBNull(0) ? null : reader.GetInt32(0));
        }

        return result;
    }

    private async Task<int> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
