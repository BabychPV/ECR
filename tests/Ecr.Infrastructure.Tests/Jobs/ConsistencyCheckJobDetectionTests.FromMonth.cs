using Ecr.Domain.Entities.Configuration;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// B2 (знахідка 11): нічна перевірка узгодженості бере «живі» версії і зі ШКАЛИ проєкту (<c>doc.ProjectTemplateVersion</c>):
/// після переносу «з місяця X» періоди до X живуть на старій версії, яка вже не чинна ні в <c>Project.TemplateVersionId</c>,
/// ні в <c>doc.ProjectTemplate</c>.
/// </summary>
public sealed partial class ConsistencyCheckJobDetectionTests
{
    /// <summary>
    /// Проєкт перенесено «з лютого» на v2; січень живе на v1. Колонка <c>Calculated</c> без прив'язки у v1 — знахідка
    /// <c>UNBOUND_CALCULATED_COLUMN</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація: прибрати з <c>ConsistencyCheckJob.LiveTemplateVersions</c> версії шкали (<c>ProjectTemplateVersions</c>) —
    /// червоне: знахідки немає (v1 не чинна ніде, крім шкали).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B2-11")]
    public async Task B2_колонка_Calculated_у_старій_версії_якою_живуть_періоди_до_X_дає_знахідку()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(rowCount: 1, ct: CancellationToken.None);

        await using (var db = builder.CreateContext())
        {
            var target = new TemplateVersion(
                doc.TemplateId, "2.0.0.1", 1, new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc), doc.TemplateVersionId);
            db.TemplateVersions.Add(target);
            await db.SaveChangesAsync(CancellationToken.None);

            // Стан після переносу «з 202602»: чинна версія — v2 (проєкт і пара проєкт × шаблон), шкала: 202601 → v1, 202602 → v2.
            var (project, template, source, moved) = (doc.ProjectId, doc.TemplateId, doc.TemplateVersionId, target.Id);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.Project SET TemplateVersionId = {moved} WHERE Id = {project};
                UPDATE doc.ProjectTemplate SET CurrentTemplateVersionId = {moved} WHERE ProjectId = {project} AND TemplateId = {template};
                DELETE FROM doc.ProjectTemplateVersion WHERE ProjectId = {project};
                INSERT doc.ProjectTemplateVersion (ProjectId, TemplateId, FromPeriodKey, TemplateVersionId)
                VALUES ({project}, {template}, 202601, {source}), ({project}, {template}, 202602, {moved});
                """, CancellationToken.None);
        }

        var (columnId, _, _) = await AddCalculatedColumnAsync(builder, doc);

        await RunJobAsync();

        Assert.NotNull(await FindIssueAsync("UNBOUND_CALCULATED_COLUMN", "cfg.ColumnDef", columnId));
    }
}
