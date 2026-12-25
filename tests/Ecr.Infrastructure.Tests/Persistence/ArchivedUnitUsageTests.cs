// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedUnitUsageTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Units;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Units;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A unit that only cells of an archived year name is used: it is neither deleted nor given another factor. The archive has no foreign key, so
/// a deleted unit would leave numbers without one, and the year could not be given back.
/// </summary>
[Collection("SqlServer")]
public sealed class ArchivedUnitUsageTests(SqlServerFixture sql)
{
    private const int Period = 202706;
    private const int UserId = 9;
    private static readonly string[] UnitCodes = ["ad", "af"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-U2")]
    public async Task A_unit_of_an_archived_year_is_neither_deleted_nor_changed()
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, columnCount: 2, rowCount: 1);
        var units = await ArrangeUnitsAsync(document);

        var states = await new ArchivedYearStates(sql.ConnectionString, document).AskInEachAsync(
            async () => $"deletion: {await DeleteAsync(units[0])}; factor: {await ChangeFactorAsync(units[1])}",
            // Without the check the unit is gone, and the keys of the live cells would refuse the return: the month has to come back for other tests.
            $"""
            UPDATE arc.CellValue SET ValueUnitId = NULL
             WHERE PeriodKey = {Period} AND TableRowId = {document.RowIds[0]} AND ValueUnitId NOT IN (SELECT Id FROM uom.Unit);
            """);

        const string expected = "deletion: ECR-UOM-0409 err.ECR-UOM-0409.unitInUse, 1 data; factor: ECR-UOM-0409 err.ECR-UOM-0409.unitFactorInUse, 1 data";
        Assert.True(states.All(s => s.Answer == expected), string.Join("\n", states.Select(s => $"{s.State}: {s.Answer}")));
    }

    private async Task<string> DeleteAsync(int unitId)
    {
        await using var db = sql.CreateContext();
        if (!await db.Units.AnyAsync(u => u.Id == unitId))
        {
            return "deleted before";
        }

        return await AnswerAsync(
            () => new DeleteUnitHandler(new UnitStore(db), new UnitOfWork(db), Access(), User()).HandleAsync(unitId, CancellationToken.None));
    }

    /// <summary>Another factor each time: the same one is no change and is always taken.</summary>
    private async Task<string> ChangeFactorAsync(int unitId)
    {
        await using var db = sql.CreateContext();
        var unit = await db.Units.AsNoTracking().SingleAsync(u => u.Id == unitId);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2027, 6, 15, 9, 0, 0, DateTimeKind.Utc));
        var handler = new UpdateUnitHandler(new UnitStore(db), new UnitOfWork(db), Access(), User(), Substitute.For<IAuditWriter>(), clock);
        return await AnswerAsync(() => handler.HandleAsync(
            unitId, unit.SymbolL10n.Values, unit.NameL10n.Values, unit.FactorToBase + 1m, unit.OffsetToBase, UnitVersion.Of(unit), CancellationToken.None));
    }

    private static async Task<string> AnswerAsync(Func<Task> action)
    {
        try
        {
            await action();
            return "done";
        }
        catch (ConcurrencyConflictException refusal)
        {
            var references = Assert.IsAssignableFrom<IReadOnlyList<UsageItemDto>>(refusal.Details!["references"]);
            Assert.Equal(refusal.Details["total"], references.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return $"{refusal.ErrorCode} {refusal.Details["messageKey"]}, {references.Count} {string.Join(",", references.Select(r => r.Kind).Distinct())}";
        }
    }

    /// <summary>Two units, each in one cell of the document: one to delete, one to change.</summary>
    private async Task<int[]> ArrangeUnitsAsync(TestDocument document)
    {
        await using var db = sql.CreateContext();
        var dimension = await db.Dimensions.OrderBy(d => d.Id).FirstAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        Unit[] units = [.. UnitCodes.Select(c => new Unit(
            EcrCode.Create(c + tag), Name(c), Name($"Unit {c}"), dimension.Id, isBase: false, factorToBase: 2m, offsetToBase: 0m))];
        db.Units.AddRange(units);
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueUnitId, IsCalculated, IsEmpty)
            VALUES ({Period}, {document.RowIds[0]}, {document.ColumnDefIds[0]}, {document.TableDefId}, 5, {units[0].Id}, 0, 0),
                   ({Period}, {document.RowIds[0]}, {document.ColumnDefIds[1]}, {document.TableDefId}, 5, {units[1].Id}, 0, 0)
            """);
        return [units[0].Id, units[1].Id];
    }

    private static IAccessDecisionService Access()
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Uom.EditCatalog").Build());
        return access;
    }

    private static ICurrentUser User()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return user;
    }

    private static LocalizedText Name(string en) => new(new Dictionary<string, string> { ["en"] = en });
}
