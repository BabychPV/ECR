// tests/Ecr.Application.Tests/Templates/PublishCalculationTargetTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// integ-source-doc-reader-generic (review of #1461, MED 1): a calculated row of a month table that no short formula name fills
/// (no <see cref="RowDef.CalculationTarget"/>, or one shared with another row) stays empty without a word, so publish refuses it.
/// A row that is already so in the published version is let through: its results do not change. Real handler, real SQL Server.
/// </summary>
/// <remarks>Mutation: skip the comparison with the published version - the "already so" test is red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "integ-source-doc-reader-generic")]
public sealed class PublishCalculationTargetTests(SqlServerFixture sql)
{
    private const string Key = "err.ECR-TMPL-0422.calculatedRowNotAddressed";
    private static readonly DateTime Now = new(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Calculated_row_without_a_target_is_refused()
    {
        var version = await VersionAsync(await TemplateAsync(), "1.0.0.0", ("Calc.New", null), ("Calc.Ok", "Ok"));

        var error = await PublishAsync(version);

        Assert.Equal(Key, error?.Details!["messageKey"]);
        Assert.Equal("Calc.New", error!.Details!["rows"]);
        Assert.Equal("SRC_A", error.Details["tableCode"]);
    }

    [Fact]
    public async Task Rows_that_share_a_target_are_refused()
    {
        var version = await VersionAsync(await TemplateAsync(), "1.0.0.0", ("Calc.A", "Total"), ("Calc.B", "Total"));

        var error = await PublishAsync(version);

        Assert.Equal(Key, error?.Details!["messageKey"]);
        Assert.Equal("Calc.A, Calc.B", error!.Details!["rows"]);
    }

    /// <summary>The full key as the target says "formulas use the full key"; an input row needs no target.</summary>
    [Fact]
    public async Task Own_target_or_the_full_key_is_published()
        => Assert.Null(await PublishAsync(
            await VersionAsync(await TemplateAsync(), "1.0.0.0", ("Calc.A", "A"), ("Calc.B", "Calc.B"))));

    [Fact]
    public async Task Rows_already_so_in_the_published_version_pass_and_only_a_new_one_is_refused()
    {
        var template = await TemplateAsync();
        await VersionAsync(template, "1.0.0.0", published: true, ("Calc.Old", null), ("Calc.A", "Total"), ("Calc.B", "Total"));

        Assert.Null(await PublishAsync(
            await VersionAsync(template, "2.0.0.0", ("Calc.Old", null), ("Calc.A", "Total"), ("Calc.B", "Total"))));

        var error = await PublishAsync(
            await VersionAsync(template, "3.0.0.0", ("Calc.Old", null), ("Calc.A", "Total"), ("Calc.B", "Total"), ("Calc.New", null)));
        Assert.Equal("Calc.New", error?.Details!["rows"]);
    }

    private async Task<BusinessRuleException?> PublishAsync(int versionId)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Template.Publish").Build());
        await using var db = sql.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var handler = new PublishTemplateVersionHandler(
            new Repository<TemplateVersion, int>(db), new TemplateVersionStore(db), new RealFormulaEngine(),
            new CalculationBindingStore(db), new MetadataCache(memory, db), new UnitCatalog(db), access, user, new AuditWriter(db),
            new UnitOfWork(db), new TestClock(Now), new Ecr.Infrastructure.Reporting.ReportViewGenerator(db));
        try
        {
            await handler.PublishAsync(versionId, userId: 9, reason: "Test", CancellationToken.None);
            return null;
        }
        catch (BusinessRuleException error)
        {
            return error;
        }
    }

    private async Task<int> TemplateAsync()
    {
        await using var db = sql.CreateContext();
        var template = new Template(EcrCode.Create($"CT{Guid.NewGuid():N}"[..12]), Name("Source"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        return template.Id;
    }

    private Task<int> VersionAsync(int templateId, string number, params (string Key, string? Target)[] calculated)
        => VersionAsync(templateId, number, published: false, calculated);

    /// <summary>One month table: the input row <c>In.Gas</c> and the calculated rows.</summary>
    private async Task<int> VersionAsync(int templateId, string number, bool published, params (string Key, string? Target)[] calculated)
    {
        await using var db = sql.CreateContext();
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create("Gas"), Name("Gas"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("SRC_A"), Name("A"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var month = new ColumnDef(table.Id, EcrCode.Create("M01"), Name("M01"), 1, CellDataType.Decimal);
        month.SetMonth(true, 1);
        db.ColumnDefs.Add(month);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("In.Gas"), 1, Name("Gas"), RowKind.Item));
        var ordinal = 1;
        foreach (var (key, target) in calculated)
        {
            var row = new RowDef(table.Id, RowKey.Create(key), ++ordinal, Name(key), RowKind.Item);
            row.SetCalculationRole(RowCalculationRole.Calculated);
            row.SetCalculationTarget(target);
            db.RowDefs.Add(row);
        }

        await db.SaveChangesAsync();
        if (published)
        {
            version.Publish(1, Now);
            await db.SaveChangesAsync();
        }

        return version.Id;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
