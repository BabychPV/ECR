// tests/Ecr.Infrastructure.Tests/Persistence/PeriodStatesSheetRuleEdgeCasesTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ perf-doc-cold-open: смуга станів року (<c>DocumentSummary.PeriodStates</c>) застосовує правило B2
/// (<see cref="PeriodSheetScope"/>) у пам'яті, а не в SQL. Тест закріплює крайні випадки з очікуваними станами й звіряє
/// смугу з еталоном — SQL-виглядом правила (<see cref="PeriodSheetScope.InPeriod"/>) + рядками <c>wf.ApprovalState</c>.
/// </summary>
/// <remarks>
/// Світ як у <c>PeriodSheetScopeTests</c>: шаблон T — v1 (A, B, D), v2 (A, C, D видалений); шкала v1 з 202601, v2 з 202603;
/// документ 1 — A(v2), B(v1, зник у v2), C(v2, новий), D(v1). Документ 2 — власний шаблон T2 (w1 з 202601, w2 з 202604).
/// Документ 3 — без аркушів. Мутаційний доказ: у <c>PeriodStatesBatchAsync</c> не відсіювати аркуш без відповідника у версії
/// (<c>def is null</c>) — документ 1 у 202603 стає «частково», червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class PeriodStatesSheetRuleEdgeCasesTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly int[] Periods = [202601, 202602, 202603, 202604, 202612];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Смуга_року_тримає_правило_B2_аркуш_якого_немає_у_версії_копія_і_документ_без_аркушів()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = sql.CreateContext();
        var (_, v1, v2) = await TemplateAsync(db, "PSE" + tag);
        var (template2, w1, w2) = await TemplateAsync(db, "PSF" + tag);
        var a1 = Sheet(db, v1, "A" + tag);
        var b1 = Sheet(db, v1, "B" + tag);
        var d1 = Sheet(db, v1, "D" + tag);
        var a2 = Sheet(db, v2, "A" + tag);
        var c2 = Sheet(db, v2, "C" + tag);
        var d2 = Sheet(db, v2, "D" + tag);
        var wa1 = Sheet(db, w1, "A" + tag);
        var wa2 = Sheet(db, w2, "A" + tag);
        await db.SaveChangesAsync();
        d2.SoftDelete(1, Now);

        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var project = new Project(
            EcrCode.Create("PRE" + tag), Name(tag), new DateOnly(2025, 12, 1), new DateOnly(2026, 12, 31),
            v2.Id, PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        foreach (var period in Periods)
        {
            var key = new PeriodKey(period);
            db.Periods.Add(new Period(project.Id, key, (byte)key.Sequence, new DateOnly(key.Year, key.Sequence, 1),
                new DateOnly(key.Year, key.Sequence, DateTime.DaysInMonth(key.Year, key.Sequence))));
        }

        db.ProjectTemplates.Add(new ProjectTemplate(project.Id, template2.Id, w2.Id));
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(project.Id, v1.TemplateId, 202601, v1.Id),
            new ProjectTemplateVersion(project.Id, v1.TemplateId, 202603, v2.Id),
            new ProjectTemplateVersion(project.Id, template2.Id, 202601, w1.Id),
            new ProjectTemplateVersion(project.Id, template2.Id, 202604, w2.Id));
        var document1 = new Document(project.Id, "PE1" + tag, 1, Now);
        document1.IncludeSheet(a2.Id);
        document1.IncludeSheet(b1.Id);
        document1.IncludeSheet(c2.Id);
        document1.IncludeSheet(d1.Id);
        var document2 = new Document(project.Id, "PE2" + tag, 1, Now, template2.Id);
        document2.IncludeSheet(wa2.Id);
        var document3 = new Document(project.Id, "PE3" + tag, 1, Now);
        db.Documents.AddRange(document1, document2, document3);
        await db.SaveChangesAsync();

        // Повторений аркуш: копія A документа 1.
        var rowA = await db.DocumentSheets.SingleAsync(s => s.DocumentId == document1.Id && s.SheetDefId == a2.Id);
        var copy = rowA.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();

        void State(long document, int sheetDef, int period, DocumentStatus status, long? copyId = null)
        {
            var state = new ApprovalState(document, sheetDef, period, copyId);
            state.Submit(1, Now);
            if (status == DocumentStatus.Approved)
            {
                state.Approve(1, Now);
            }
            else if (status == DocumentStatus.Rejected)
            {
                state.Reject(1, "test", Now);
            }

            db.ApprovalStates.Add(state);
        }

        // Документ 1: стани старих періодів — під аркушами v1 (a1/b1/d1), нових — під v2 (a2/c2).
        State(document1.Id, a1.Id, 202601, DocumentStatus.Submitted);
        State(document1.Id, b1.Id, 202601, DocumentStatus.Approved);
        State(document1.Id, a1.Id, 202602, DocumentStatus.Submitted);
        State(document1.Id, b1.Id, 202602, DocumentStatus.Submitted);
        State(document1.Id, d1.Id, 202602, DocumentStatus.Submitted);
        State(document1.Id, a2.Id, 202603, DocumentStatus.Approved);
        State(document1.Id, c2.Id, 202603, DocumentStatus.Approved);
        State(document1.Id, a2.Id, 202603, DocumentStatus.Submitted, copy.Id);
        State(document1.Id, a2.Id, 202604, DocumentStatus.Rejected);
        // Стан під аркушем, якого у версії періоду немає (b1 у 202603), не має рахуватися.
        State(document1.Id, b1.Id, 202603, DocumentStatus.Rejected);
        // Документ 2: власний шаблон — шкала w1 з 202601, w2 з 202604.
        State(document2.Id, wa1.Id, 202602, DocumentStatus.Approved);
        State(document2.Id, wa2.Id, 202604, DocumentStatus.Submitted);
        await db.SaveChangesAsync();

        await using var read = sql.CreateContext();
        var page = await new DocumentStore(read).ListAsync(
            project.Id, new PeriodKeyFilter(null), new DocumentListFilter(null, null, Year: 2026),
            new CursorRequest(Limit: 50), visibleProjectIds: null, CancellationToken.None);
        Dictionary<string, string[]> Strip(long id) => new()
        {
            ["keys"] = [.. page.Items.Single(d => d.Id == id).PeriodStates!.Select(s => s.PeriodKey.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            ["states"] = [.. page.Items.Single(d => d.Id == id).PeriodStates!.Select(s => s.State)],
        };

        Assert.Equal(["202601", "202602", "202603", "202604", "202612"], Strip(document1.Id)["keys"]);
        // Документ 1: 01 — A подано, B затверджено, D — ні (частково); 02 — A, B, D подані, але копія A без стану → частково; 03 — B/D не рахуються, є копія A:
        // A затверджено, C затверджено, копія подана → «подано»; 04 — A відхилено; 12 — без станів.
        Assert.Equal(["PartlySubmitted", "PartlySubmitted", "Submitted", "Rejected", "Draft"], Strip(document1.Id)["states"]);
        // Документ 2: 02 — старий аркуш w1 затверджено; 04 — w2 подано.
        Assert.Equal(["Draft", "Approved", "Draft", "Submitted", "Draft"], Strip(document2.Id)["states"]);
        // Документ без аркушів — чернетка в кожному періоді.
        Assert.Equal(["Draft", "Draft", "Draft", "Draft", "Draft"], Strip(document3.Id)["states"]);

        // Еталон: SQL-вигляд правила + стани року (незалежно від розбору в пам'яті).
        var rule = await PeriodSheetScope.InPeriods(
                read, read.DocumentSheets.Where(s => s.DocumentId == document1.Id || s.DocumentId == document2.Id || s.DocumentId == document3.Id),
                read.Periods.Where(p => p.ProjectId == project.Id).Select(p => p.PeriodKeyValue))
            .Select(r => new { r.Sheet.Id, r.Sheet.DocumentId, r.Sheet.CopyOfId, r.PeriodKey, r.StateSheetDefId })
            .ToListAsync();
        var states = await read.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == document1.Id || a.DocumentId == document2.Id)
            .ToListAsync();
        foreach (var id in new[] { document1.Id, document2.Id, document3.Id })
        {
            var expected = Periods.Select(period =>
            {
                var rows = rule.Where(r => r.DocumentId == id && r.PeriodKey == period && r.StateSheetDefId != null).ToList();
                int Count(DocumentStatus status) => rows.Count(r => states.Any(a => a.DocumentId == id && a.PeriodKey == period
                    && a.SheetDefId == r.StateSheetDefId && (a.SheetCopyId == r.Id || (a.SheetCopyId == null && r.CopyOfId == null)) && a.Status == status));
                return DocumentStore.CellState(rows.Count, Count(DocumentStatus.Rejected), Count(DocumentStatus.Submitted), Count(DocumentStatus.Approved));
            });
            Assert.Equal(expected, page.Items.Single(d => d.Id == id).PeriodStates!.Select(s => s.State));
        }
    }

    private static async Task<(Template Template, TemplateVersion V1, TemplateVersion V2)> TemplateAsync(EcrDbContext db, string code)
    {
        var template = new Template(EcrCode.Create(code), Name(code), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var v1 = new TemplateVersion(template.Id, "1", 1, Now);
        db.TemplateVersions.Add(v1);
        await db.SaveChangesAsync();
        var v2 = new TemplateVersion(template.Id, "2", 1, Now, v1.Id);
        db.TemplateVersions.Add(v2);
        await db.SaveChangesAsync();
        return (template, v1, v2);
    }

    private static SheetDef Sheet(EcrDbContext db, TemplateVersion version, string code)
    {
        var sheet = new SheetDef(version.Id, EcrCode.Create(code), Name(code), 1);
        db.SheetDefs.Add(sheet);
        return sheet;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
