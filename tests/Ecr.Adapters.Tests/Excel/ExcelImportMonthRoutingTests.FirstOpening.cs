// tests/Ecr.Adapters.Tests/Excel/ExcelImportMonthRoutingTests.FirstOpening.cs
using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>H09: a workbook writes into a month nobody has opened yet, in a table that gets rows of a permit.</summary>
public sealed partial class ExcelImportMonthRoutingTests
{
    /// <summary>
    /// The new month gets the rows of the permit, and these show in every month of the sheet and of the sheets that read it. All of them
    /// are locked in the first call, in the order of all writers. One that came later would be waited for with the others in hand.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H09")]
    public async Task A_month_that_opens_for_the_first_time_locks_no_sheet_after_the_first_call()
    {
        const int December = 202612;
        var world = await ArrangeAsync(closedMonths: []);
        var (reader, binding) = await BoundAndReadAsync(world.Doc);
        try
        {
            var bindings = Substitute.For<IPermitBindingStore>();
            bindings.AnyActiveRowsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(true);
            var sheets = new List<SheetPeriod>();
            var version = await VersionOfRowAsync(world);

            await using var db = CreateContext();
            var (patch, uow) = Patch(db, world.Doc.ProjectId, [], sheets, bindings);
            await uow.ExecuteInTransactionAsync(
                async ct =>
                {
                    await patch.HandleWorkbookAsync(
                        [new PatchCellsRequest(
                            world.Doc.TableInstanceId, Oct, CellChangeOrigins.Import,
                            [new PatchRow(
                                world.RowKey, version,
                                [new PatchCell(world.Codes[CodeIndex("M12")], 12m, Expected: new ExpectedCellValue(null))])])],
                        new List<RecalculationSeed>(),
                        new List<RowWindowChange>(),
                        ct);
                },
                CancellationToken.None);

            Assert.Contains(await StoredAsync(world), s => s.Period == December && s.Value == 12m);
            var text = string.Join(" ", sheets.Select(s => (s.SheetDefId == reader ? "reader:" : "own:") + (s.PeriodKey % 100)));
            Assert.True(sheets.Exists(s => s.SheetDefId == reader), $"The reader sheet is not locked, so nothing is proven: {text}");

            // The first call takes them ascending. The first one asked again ends it; after that nothing new may come.
            var first = sheets.TakeWhile((s, i) => sheets.IndexOf(s) == i).ToList();
            var late = sheets.Skip(first.Count).Except(first).ToList();
            Assert.True(late.Count == 0, $"{late.Count} sheets are locked late: {text}");
            Assert.True(
                first.SequenceEqual(first.OrderBy(s => s.SheetDefId).ThenBy(s => s.PeriodKey)), $"The order of the locks is broken: {text}");
        }
        finally
        {
            await using var db = CreateContext();
            await db.PermitSheetBindings.Where(b => b.Id == binding).ExecuteDeleteAsync();
        }
    }

    /// <summary>An active permit binding of the table, and another sheet with a formula that reads it.</summary>
    private async Task<(int ReaderSheet, int Binding)> BoundAndReadAsync(TestDocument doc)
    {
        await using var db = CreateContext();
        var tag = doc.DocumentId.ToString(CultureInfo.InvariantCulture);
        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"RS{tag}"), Name("Reader"), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, sheet.Id));
        var table = new TableDef(sheet.Id, EcrCode.Create($"RT{tag}"), Name("Reader"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(table.Id, EcrCode.Create($"RC{tag}"), Name("Reader"), 1, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, doc.TableDefId, rowKey: null, doc.ColumnDefIds[1], filterJson: null, periodOffset: null, sortOrder: 0));

        var header = new RegistryDef(EcrCode.Create($"WH{tag}"), Name("Permits"), isTemporal: true);
        var list = new RegistryDef(EcrCode.Create($"WL{tag}"), Name("Rows"), isTemporal: false);
        db.RegistryDefs.AddRange(header, list);
        await db.SaveChangesAsync();
        var type = new PermitTypeDef(EcrCode.Create($"WT{tag}"), Name("Type"), PermitCategory.Air, header.Id);
        db.PermitTypeDefs.Add(type);
        await db.SaveChangesAsync();
        var typeTable = new PermitTypeTable(type.Id, EcrCode.Create($"WTT{tag}"), Name("Table"), 1, list.Id);
        db.PermitTypeTables.Add(typeTable);
        await db.SaveChangesAsync();
        var binding = new PermitSheetBinding(
            EcrCode.Create($"WB{tag}"), doc.TemplateVersionId, doc.TableDefId, type.Id, typeTable.Id,
            PermitBindingMode.Rows, PermitSelectionRule.ByFacilityPeriodEnd, null);
        db.PermitSheetBindings.Add(binding);
        await db.SaveChangesAsync();
        return (sheet.Id, binding.Id);
    }

    private async Task<string> VersionOfRowAsync(World world)
    {
        await using var db = CreateContext();
        var rows = await new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now))
            .GetRowsBatchAsync([world.Doc.TableInstanceId], new PeriodKey(Oct), CancellationToken.None);
        return rows[world.Doc.TableInstanceId].Single(r => r.RowKey == world.RowKey).RowVersion;
    }

    /// <summary>The real service with the real locks; the permit itself has no rows to give.</summary>
    private PermitBindingService PermitRows(
        EcrDbContext db, IPermitBindingStore bindings, ISheetEditGate gate, TestClock clock, IMonthColumnRouter router)
        => new(
            db, new BulkCellLoader(sql.ConnectionString, 1000), bindings, Substitute.For<IPermitTypeStore>(), Substitute.For<IPermitResolver>(),
            Substitute.For<IRegistrySnapshotLoader>(), Substitute.For<IDocumentHeaderStore>(), Substitute.For<IRegistryStore>(),
            Substitute.For<IPeriodStore>(), Substitute.For<ICellStore>(), Substitute.For<IAuditWriter>(), Substitute.For<IRowChangeAudit>(),
            gate, clock, monthRouter: router);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
