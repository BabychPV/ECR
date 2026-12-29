using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// F264: a formula that combines amounts of rows with different units. The unit of a row stands in the unit column after the amounts, where
/// a person chooses it, or in the template row (<see cref="Ecr.Application.Documents.RowUnits"/>). The check of units knows only columns
/// and says nothing: the publication names the sheet, the table, the column and the units, and does not refuse.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage4)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "ФВ-16.8")]
public sealed class PublishMixedUnitsTests(SqlServerFixture sql)
{
    private const int Actor = 9;
    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    // Names of two templates: nothing depends on a name.
    private static readonly Names Waste = new("Waste", "Items", "Amount", "Moved", "AmountUnit", "Totals", "Total");
    private static readonly Names Fuel = new("Boilers", "Burnt", "Volume", "Spare", "Measure", "Summary", "Year");

    /// <summary>Sheet; whether a person chooses the unit in each row; default of that column; units of the two template rows; units told.</summary>
    public static TheoryData<string, bool, string?, string?, string?, string?> Cases => new()
    {
        { "Waste", false, null, "kg", "t", "kg, t" },
        { "Boilers", false, null, "kg", "t", "kg, t" },
        { "Waste", false, null, "kg", "kg", null },
        { "Waste", false, null, null, null, null },
        { "Waste", true, null, null, null, "" },
        { "Boilers", true, null, null, null, "" },
        { "Boilers", true, "kg", null, null, null },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_sum_over_rows_with_different_units_is_published_with_a_warning(
        string sheet, bool chosen, string? chosenDefault, string? first, string? second, string? told)
    {
        var names = sheet == Waste.Sheet ? Waste : Fuel;
        var versionId = await DraftAsync(names, chosen, chosenDefault, first, second);

        var before = await PreviewAsync(versionId);
        var answer = await PublishAsync(versionId);

        // The dialog says before the press what the answer says after it.
        Assert.Equal(answer.GetProperty("MixedUnits").GetRawText(), before.GetProperty("MixedUnits").GetRawText());

        await using var db = Context();
        Assert.Equal(TemplateVersionStatus.Published, (await db.TemplateVersions.AsNoTracking().SingleAsync(v => v.Id == versionId)).Status);
        var lines = Warnings(answer);
        if (told is null)
        {
            Assert.Empty(lines);
            return;
        }

        // The amount does not stand right before the unit column: one more column of numbers is between them.
        var line = Assert.Single(lines);
        Assert.Equal(
            (names.Sheet, names.Totals, names.Total, told, chosen),
            (Text(line, "SheetNameL10n"), Text(line, "TableNameL10n"), string.Join(", ", Texts(line, "NamesL10n")),
                string.Join(", ", Texts(line, "UnitsL10n").Order(StringComparer.Ordinal)), line.GetProperty("ChosenInRows").GetBoolean()));
    }

    private static List<JsonElement> Warnings(JsonElement answer)
        => answer.TryGetProperty("MixedUnits", out var lines) ? [.. lines.EnumerateArray()] : [];

    private static string Text(JsonElement line, string property) => En(line.GetProperty(property));

    private static IEnumerable<string> Texts(JsonElement line, string property) => line.GetProperty(property).EnumerateArray().Select(En);

    private static string En(JsonElement text) => text.GetProperty("Values").GetProperty("en").GetString()!;

    private static (IAccessDecisionService Access, ICurrentUser User) Publisher()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Actor);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission(PublishTemplateVersionHandler.Permission).Build());
        return (access, user);
    }

    private async Task<JsonElement> PreviewAsync(int versionId)
    {
        var (access, user) = Publisher();
        var columns = Substitute.For<ITemplateConnectionStore>();
        columns.ListUnconnectedColumnsAsync(versionId, Arg.Any<CancellationToken>()).Returns([]);
        await using var db = Context();
        var handler = new GetTemplateConnectionsHandler(
            new TemplateOutputConnector(
                columns, new CalculationBindingStore(db), Substitute.For<IMethodologyStore>(), MonthColumnCodes.Default, new TestClock(Now)),
            new TemplateVersionStore(db),
            new RealFormulaEngine(),
            new UnitCatalog(db),
            access,
            user);

        return JsonSerializer.SerializeToElement(await handler.HandleAsync(versionId, CancellationToken.None));
    }

    private async Task<JsonElement> PublishAsync(int versionId)
    {
        var (access, user) = Publisher();
        await using var db = Context();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var handler = new PublishTemplateVersionHandler(
            new Repository<TemplateVersion, int>(db),
            new TemplateVersionStore(db),
            new RealFormulaEngine(),
            new CalculationBindingStore(db),
            new MetadataCache(memory, db),
            new UnitCatalog(db),
            access,
            user,
            new AuditWriter(db),
            new UnitOfWork(db),
            new TestClock(Now),
            Substitute.For<IReportViewGenerator>());

        return JsonSerializer.SerializeToElement(await handler.PublishAsync(versionId, Actor, "Test", CancellationToken.None));
    }

    /// <summary>A table with an amount, one more column of numbers, then the unit of the row; and a table with the sum of two amounts.</summary>
    private async Task<int> DraftAsync(Names names, bool chosen, string? chosenDefault, string? firstUnit, string? secondUnit)
    {
        await using var db = Context();
        var units = (await new UnitCatalog(db).GetAsync(CancellationToken.None)).Units;

        var template = new Template(EcrCode.Create($"MU{Guid.NewGuid().ToString("N")[..8]}"), Name("Template"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();

        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();

        var sheet = new SheetDef(version.Id, EcrCode.Create(names.Sheet), Name(names.Sheet), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();

        var items = new TableDef(
            sheet.Id, EcrCode.Create(names.Items), Name(names.Items), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        var totals = new TableDef(
            sheet.Id, EcrCode.Create(names.Totals), Name(names.Totals), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.AddRange(items, totals);
        await db.SaveChangesAsync();

        var total = new ColumnDef(totals.Id, EcrCode.Create(names.Total), Name(names.Total), 1, CellDataType.Decimal);
        var unitColumn = new ColumnDef(items.Id, EcrCode.Create(names.Unit), Name(names.Unit), 3, chosen ? CellDataType.Unit : CellDataType.String);
        unitColumn.SetPresentation(chosenDefault is null ? null : UnitId(chosenDefault).ToString(CultureInfo.InvariantCulture), null, null);
        db.ColumnDefs.AddRange(
            new ColumnDef(items.Id, EcrCode.Create(names.Amount), Name(names.Amount), 1, CellDataType.Decimal),
            new ColumnDef(items.Id, EcrCode.Create(names.Between), Name(names.Between), 2, CellDataType.Decimal),
            unitColumn,
            total);
        db.RowDefs.AddRange(
            Row(items.Id, "7001001", 1, firstUnit),
            Row(items.Id, "7001002", 2, secondUnit),
            Row(totals.Id, "7009000", 1, null));
        await db.SaveChangesAsync();

        var formula = new FormulaDef(
            totals.Id, FormulaScope.Column, $"SUM([{names.Items}].[7001001:7001002].[{names.Amount}])", ExpressionDialect.Template);
        formula.AssignColumn(total.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        return version.Id;

        int UnitId(string code) => units[code].Id;

        RowDef Row(int tableId, string key, int ordinal, string? unit)
        {
            var row = new RowDef(tableId, RowKey.Create(key), ordinal, Name(key), RowKind.Item);
            row.SetUnit(unit is null ? null : UnitId(unit));
            return row;
        }
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Names(string Sheet, string Items, string Amount, string Between, string Unit, string Totals, string Total);
}
