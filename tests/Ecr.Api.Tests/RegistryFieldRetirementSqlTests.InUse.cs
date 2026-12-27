using Ecr.Application.Errors;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Which readers count: the versions that months not yet approved calculate with, whatever their status, and the newest published
/// version of each template. An old version that nobody uses, or uses only for approved months, does not refuse.
/// </summary>
public sealed partial class RegistryFieldRetirementSqlTests
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(TemplateVersionStatus.Draft)]
    [InlineData(TemplateVersionStatus.Deprecated)]
    public async Task A_version_of_any_status_that_an_unapproved_month_uses_refuses_and_names_the_month(TemplateVersionStatus status)
    {
        var (registry, _) = await UsedVersionAsync(status, approved: false);

        var refused = Assert.IsType<BusinessRuleException>(await TryRetireAsync(registry));

        Assert.Equal("err.ECR-REG-0422.retireRead", refused.Details!["messageKey"]);
        Assert.Contains("2026-01", (string)refused.Details["reader"]!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_version_used_only_by_an_approved_month_does_not_refuse()
    {
        var (registry, _) = await UsedVersionAsync(TemplateVersionStatus.Deprecated, approved: true);

        Assert.Null(await TryRetireAsync(registry));
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_copy_of_a_sheet_keeps_the_month_open_until_it_is_approved_itself(bool copyApproved)
    {
        var (registry, document) = await UsedVersionAsync(TemplateVersionStatus.Deprecated, approved: true);
        await using (var db = Context())
        {
            var original = await db.DocumentSheets.SingleAsync(s => s.DocumentId == document.DocumentId);
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            if (copyApproved)
            {
                var state = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value, copy.Id);
                state.Submit(1, Now);
                state.Approve(1, Now);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync();
            }
        }

        var refused = await TryRetireAsync(registry);

        if (copyApproved)
        {
            Assert.Null(refused);
        }
        else
        {
            Assert.Equal("err.ECR-REG-0422.retireRead", Assert.IsType<BusinessRuleException>(refused).Details!["messageKey"]);
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_older_published_version_that_no_month_uses_does_not_refuse()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var oldId = await SeedDraftAsync(registry);
        await using (var db = Context())
        {
            var templateId = await db.TemplateVersions.Where(v => v.Id == oldId).Select(v => v.TemplateId).SingleAsync();
            var newer = new TemplateVersion(templateId, "2.0.0.0", 1, Now);
            db.TemplateVersions.Add(newer);
            await db.SaveChangesAsync();
            await SetStatusAsync(db, oldId, TemplateVersionStatus.Published, Now);
            await SetStatusAsync(db, newer.Id, TemplateVersionStatus.Published, Now.AddDays(1));
        }

        Assert.Null(await TryRetireAsync(registry));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_permit_rule_of_a_calculation_stream_that_reads_the_field_refuses()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using (var db = Context())
        {
            var source = new DataSource(
                EcrCode.Create("RFS_" + tag), Text("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            var methodology = new Methodology(EcrCode.Create("RFM_" + tag), Text("stream"));
            db.Methodologies.Add(methodology);
            db.PermitTypeDefs.Add(new PermitTypeDef(EcrCode.Create("RFP_" + tag), Text("permit"), PermitCategory.Air, registry.Id));
            await db.SaveChangesAsync();
            var subject = new CalcSubject(
                "RFC_" + tag, "Stream " + tag, source.Id, "SELECT EFID, StartTime FROM t", "EFID", "StartTime", methodology.Id,
                CalcSubjectGrain.Event);
            db.CalcSubjects.Add(subject);
            await db.SaveChangesAsync();
            db.CalcSubjectPermitRules.Add(new CalcSubjectPermitRule(subject.Id, 1, CalcSubjectRuleOp.Equals, "x", "Area"));
            await db.SaveChangesAsync();
            var typeCode = "RFP_" + tag;
            await db.CalcSubjects.Where(s => s.Id == subject.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.PermitTypeCode, typeCode));
        }

        var refused = Assert.IsType<BusinessRuleException>(await TryRetireAsync(registry));

        Assert.Equal("err.ECR-REG-0422.retireRead", refused.Details!["messageKey"]);
        Assert.Contains("RFC_" + tag, (string)refused.Details["reader"]!, StringComparison.Ordinal);
    }

    /// <summary>March is not approved and is calculated with the version of 31 March: it starts on the 15th, and the next one starts in April.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_methodology_version_that_starts_inside_an_open_month_refuses()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(202603);
        const string nothing = "rows from T1;\noutput O : kg = 1;";
        var reading = $"rows from T1;\noutput O : kg = REGFIELD(REGFIND(\"{registry.Code}\", \"x\"), \"Area\");";
        var (methodologyId, _, code) = await SeedLibraryAsync(nothing, MethodologyKind.DataDriven);
        await using (var db = Context())
        {
            foreach (var (number, text, from) in new[]
                     {
                         ("2.0", reading, new DateOnly(2026, 3, 15)), ("3.0", nothing, new DateOnly(2026, 4, 1)),
                     })
            {
                var version = new MethodologyVersion(methodologyId, number, CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
                version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
                version.SetScript(text, Ecr.Scripting.ScriptCompiler.Hash(text));
                db.MethodologyVersions.Add(version);
                await db.SaveChangesAsync();
                version.Publish(2, "test", from, testsPassed: true, Now);
                if (text == reading)
                {
                    db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "SCRIPT", registry.Id, fieldPath: null));
                }

                await db.SaveChangesAsync();
            }
        }

        var refused = Assert.IsType<BusinessRuleException>(await TryRetireAsync(registry));

        Assert.Equal("err.ECR-REG-0422.retireRead", refused.Details!["messageKey"]);
        Assert.Contains(code + " v2.0", (string)refused.Details["reader"]!, StringComparison.Ordinal);

        // The list of who uses the field, for a version that reads something behind it, goes by the same rule.
        await using var read = Context();
        var versionId = await read.MethodologyVersions.Where(v => v.MethodologyId == methodologyId && v.Version == "2.0").Select(v => v.Id).SingleAsync();
        read.RegistryUses.Add(RegistryUse.ForMethodologyFormula(versionId, "SCRIPT", registry.Id, fieldPath: "Area.Name"));
        await read.SaveChangesAsync();
        var usage = await new Ecr.Infrastructure.Persistence.RegistryStore(read)
            .FindFieldChainConsumersAsync(registry.Id, ["Area"], [], 10, CancellationToken.None);
        Assert.Contains(usage.Items, i => i.Label.StartsWith(code + " v2.0", StringComparison.Ordinal));
    }

    private async Task<Exception?> TryRetireAsync(RegistryDef registry)
    {
        await using var db = Context();
        return await Record.ExceptionAsync(() => Retirement(db).RetireAsync(
            registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));
    }

    /// <summary>A document with January 2026 on a version whose formula reads <c>Area</c>.</summary>
    private async Task<(RegistryDef Registry, TestDocument Document)> UsedVersionAsync(TemplateVersionStatus status, bool approved)
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(202601);
        await using var db = Context();
        var pick = new ColumnDef(document.TableDefId, EcrCode.Create("Pick"), Text("Pick"), 10, CellDataType.Lookup);
        pick.SetLookup(registry.Id);
        db.ColumnDefs.Add(pick);
        var formula = new FormulaDef(
            document.TableDefId, FormulaScope.Column, "REGFIELD([Pick], 'Area')", ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
        if (approved)
        {
            var state = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value);
            state.Submit(1, Now);
            state.Approve(1, Now);
            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync();
        await SetStatusAsync(db, document.TemplateVersionId, status, Now);
        return (registry, document);
    }

    private static Task<int> SetStatusAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, int versionId, TemplateVersionStatus status, DateTime published)
    {
        int? by = status == TemplateVersionStatus.Draft ? null : 1;
        DateTime? at = status == TemplateVersionStatus.Draft ? null : published;
        return db.TemplateVersions.Where(v => v.Id == versionId).ExecuteUpdateAsync(s => s
            .SetProperty(v => v.Status, status)
            .SetProperty(v => v.PublishedAt, at)
            .SetProperty(v => v.PublishedByUserId, by));
    }
}
