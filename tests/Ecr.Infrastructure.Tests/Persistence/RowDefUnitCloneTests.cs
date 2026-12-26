// tests/Ecr.Infrastructure.Tests/Persistence/RowDefUnitCloneTests.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F82: a new version made from an older one keeps the units of its rows, and in it a number a unit makes impossible is an error; the older
/// version keeps its warning. The snapshot of a version carries the answer.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F82")]
public sealed class RowDefUnitCloneTests(SqlServerFixture sql)
{
    [Fact]
    public async Task A_copy_keeps_the_units_of_rows_and_enforces_the_limits()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(rowCount: 2);
        await using var db = builder.CreateContext();
        var unit = await db.Units.Where(u => u.Code == "pct_vol").Select(u => u.Id).SingleAsync();
        var (first, source) = (doc.RowDefIds[0], doc.TemplateVersionId);
        await db.RowDefs.Where(r => r.Id == first).ExecuteUpdateAsync(u => u.SetProperty(r => r.UnitId, unit));

        // A version published before the limits existed.
        await db.TemplateVersions.Where(v => v.Id == source).ExecuteUpdateAsync(u => u.SetProperty(v => v.EnforcesUnitLimits, false));

        var copy = await new TemplateVersionStore(db).CloneAsync(
            source, "2.0.0.1", 1, new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);

        var rows = await db.RowDefs.AsNoTracking()
            .Where(r => db.TableDefs.Any(t => t.Id == r.TableDefId && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == copy)))
            .OrderBy(r => r.Ordinal).Select(r => r.UnitId).ToListAsync();
        Assert.Equal([unit, null], rows);
        var enforces = await db.TemplateVersions.AsNoTracking().Where(v => v.Id == source || v.Id == copy)
            .ToDictionaryAsync(v => v.Id, v => v.EnforcesUnitLimits);
        Assert.Equal((false, true), (enforces[source], enforces[copy]));
    }

    /// <summary>A version in use is not changed: the database itself refuses a unit for one of its rows.</summary>
    [Theory]
    [InlineData(TemplateVersionStatus.Published)]
    [InlineData(TemplateVersionStatus.Deprecated)]
    public async Task A_row_of_a_version_in_use_gets_no_unit(TemplateVersionStatus status)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(rowCount: 1);
        await using var db = builder.CreateContext();
        var unit = await db.Units.Where(u => u.Code == "pct_vol").Select(u => u.Id).SingleAsync();
        var (row, version) = (doc.RowDefIds[0], doc.TemplateVersionId);
        await db.TemplateVersions.Where(v => v.Id == version).ExecuteUpdateAsync(u => u
            .SetProperty(v => v.Status, status)
            .SetProperty(v => v.PublishedAt, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
            .SetProperty(v => v.PublishedByUserId, 1));

        var refused = await Assert.ThrowsAsync<SqlException>(
            () => db.RowDefs.Where(r => r.Id == row).ExecuteUpdateAsync(u => u.SetProperty(r => r.UnitId, unit)));

        Assert.Equal(50002, refused.Number);
        Assert.Null(await db.RowDefs.AsNoTracking().Where(r => r.Id == row).Select(r => r.UnitId).SingleAsync());
    }

    /// <summary>The seed gives the limits physics has, and no others: a pressure or a temperature below zero is possible.</summary>
    [Theory]
    [InlineData("pct_vol", 0, 100)]
    [InlineData("pct_wt", 0, 100)]
    [InlineData("kg_per_m3", 0, null)]
    [InlineData("kg_per_Sm3", 0, null)]
    [InlineData("t", null, null)]
    [InlineData("degC", null, null)]
    public async Task The_seed_states_the_limits_of_the_units_that_have_some(string code, int? min, int? max)
    {
        await using var db = sql.CreateContext();
        var limits = await db.Units.AsNoTracking().Where(u => u.Code == code).Select(u => new { u.MinValue, u.MaxValue }).SingleAsync();

        Assert.Equal((min, max), ((int?)limits.MinValue, (int?)limits.MaxValue));
    }
}
