// tests/Ecr.Application.Tests/Templates/PublishAmountBesideUnitWarningTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// fx-unit-check-neighbour: an amount whose unit is chosen in each row, in the column beside it. A sum over it adds tonnes to kilograms.
/// The publication checks units with the real <see cref="SnapshotUnitContext"/>, which knows only the unit column itself as a column with
/// a unit per row.
/// </summary>
/// <remarks>
/// A warning, not a refusal: a template that could be published before still can be. The real handler and the real database; the tests of
/// <c>UnitChecker</c> use a stand-in that is told which columns have a unit per row, so they do not see this.
/// </remarks>
[Collection("SqlServer")]
public sealed class PublishAmountBesideUnitWarningTests(SqlServerFixture sql)
{
    private const int Actor = 9;
    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Amount", true)]
    [InlineData("Other", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-16.8")]
    public async Task Sum_over_an_amount_with_its_unit_in_the_next_column_is_published_with_a_warning(string column, bool warned)
    {
        var versionId = await DraftAsync($"SUM([Items].[7001001:7001002].[{column}])");
        var log = new CapturingLogger();

        await PublishAsync(versionId, log);

        await using var db = Context();
        Assert.Equal(TemplateVersionStatus.Published, (await db.TemplateVersions.AsNoTracking().SingleAsync(v => v.Id == versionId)).Status);
        var found = log.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("AmountUnit", StringComparison.Ordinal))
            .Select(e => e.Message)
            .ToList();
        Assert.True(
            found.Count == (warned ? 1 : 0),
            $"SUM over {column}: expected {(warned ? "one warning" : "no warning")} that names the column AmountUnit, found {found.Count}.");
        Assert.All(found, m => Assert.Contains("Items.Amount", m, StringComparison.Ordinal));
    }

    private async Task PublishAsync(int versionId, CapturingLogger log)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Actor);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission(PublishTemplateVersionHandler.Permission).Build());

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
            Substitute.For<IReportViewGenerator>(),
            log);

        await handler.PublishAsync(versionId, Actor, "Test", CancellationToken.None);
    }

    /// <summary>Items: Amount, AmountUnit (a unit per row), Other. Totals: one column with the formula.</summary>
    private async Task<int> DraftAsync(string expression)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = Context();

        var template = new Template(EcrCode.Create($"UB{tag}"), Name("Template"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();

        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();

        var sheet = new SheetDef(version.Id, EcrCode.Create($"S{tag}"), Name("Waste"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();

        var items = new TableDef(
            sheet.Id, EcrCode.Create("Items"), Name("Items"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        var totals = new TableDef(
            sheet.Id, EcrCode.Create("Totals"), Name("Totals"), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.AddRange(items, totals);
        await db.SaveChangesAsync();

        var total = new ColumnDef(totals.Id, EcrCode.Create("Total"), Name("Total"), 1, CellDataType.Decimal);
        db.ColumnDefs.AddRange(
            new ColumnDef(items.Id, EcrCode.Create("Amount"), Name("Amount"), 1, CellDataType.Decimal),
            new ColumnDef(items.Id, EcrCode.Create("AmountUnit"), Name("Unit"), 2, CellDataType.Unit),
            new ColumnDef(items.Id, EcrCode.Create("Other"), Name("Other"), 3, CellDataType.Decimal),
            total);
        db.RowDefs.AddRange(
            new RowDef(items.Id, RowKey.Create("7001001"), 1, Name("First"), RowKind.Item),
            new RowDef(items.Id, RowKey.Create("7001002"), 2, Name("Second"), RowKind.Item),
            new RowDef(totals.Id, RowKey.Create("7009000"), 1, Name("Total"), RowKind.Item));
        await db.SaveChangesAsync();

        var formula = new FormulaDef(totals.Id, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(total.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();

        return version.Id;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class CapturingLogger : ILogger<PublishTemplateVersionHandler>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
