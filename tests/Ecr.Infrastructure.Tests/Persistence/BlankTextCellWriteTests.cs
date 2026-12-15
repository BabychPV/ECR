using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ fx-issues-counters-1215 (огляд L, п. 2): текст із самих пробілів, записаний будь-яким шляхом запису комірок
/// (<see cref="NormalizedCellStore"/> — PATCH, імпорт, перерахунок; <see cref="BulkCellLoader"/> — масове завантаження),
/// лягає в <c>doc.CellValue</c> явною порожнечею й читається назад порожнім — те саме правило, що в сітці й у перевірці
/// обов'язкових. Інакше <c>''</c> з <c>IsEmpty = 0</c> знову рахувався б «заповненим» сервером (P1-V9-0001).
/// </summary>
/// <remarks>
/// ⛔ Мутація (локально, не комітиться): прибрати <c>.Normalized()</c> у <c>NormalizedCellStore.ToCellRecords</c> —
/// червоніє <see cref="NormalizedCellStore_пише_пробіли_порожнечею"/>; у <c>BulkCellLoader.CellRecordReader.GetValue</c> —
/// червоніє <see cref="BulkCellLoader_пише_пробіли_порожнечею"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class BlankTextCellWriteTests(SqlServerFixture sql)
{
    private static readonly string[] Blanks = ["", "   ", "\t", " ", " "];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task NormalizedCellStore_пише_пробіли_порожнечею()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: Blanks.Length + 2, rowCount: 1, ct: ct);
        await using var db = builder.CreateContext();
        var store = new NormalizedCellStore(db, new ArchiveAwareCellReader(db));

        await store.ApplyAsync(
            new CellChangeSet(doc.TableInstanceId, Records(doc), [], doc.RowIds, ChangedByUserId: 1, IsLateEdit: false),
            ct);

        AssertBlankAsEmpty(doc, await store.ReadSliceAsync(doc.TableInstanceId, doc.PeriodKey, ct));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task BulkCellLoader_пише_пробіли_порожнечею()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202607, columnCount: Blanks.Length + 2, rowCount: 1, ct: ct);

        await new BulkCellLoader(sql.ConnectionString, 1000).LoadAsync(Records(doc), ct);

        await using var db = builder.CreateContext();
        var store = new NormalizedCellStore(db, new ArchiveAwareCellReader(db));
        AssertBlankAsEmpty(doc, await store.ReadSliceAsync(doc.TableInstanceId, doc.PeriodKey, ct));
    }

    /// <summary>Колонка 0 — ключ рядка будівника; 1..N — «пробіли»; остання — справжній текст із пробілами довкола.</summary>
    private static List<CellRecord> Records(TestDocument doc)
    {
        var row = doc.RowIds[0];
        var records = Blanks
            .Select((blank, i) => new CellRecord(
                new CellAddress(doc.PeriodKey, row, doc.ColumnDefIds[i + 1]), doc.TableDefId, new CellValueData { ValueString = blank }))
            .ToList();
        records.Add(new CellRecord(
            new CellAddress(doc.PeriodKey, row, doc.ColumnDefIds[Blanks.Length + 1]), doc.TableDefId, new CellValueData { ValueString = " x " }));

        return records;
    }

    private static void AssertBlankAsEmpty(TestDocument doc, IReadOnlyList<CellRecord> slice)
    {
        for (var i = 0; i < Blanks.Length; i++)
        {
            var column = doc.ColumnDefIds[i + 1];
            var cell = Assert.Single(slice, c => c.Address.ColumnDefId == column);
            Assert.True(cell.Value.IsEmpty, $"«{Blanks[i]}» (U+{(Blanks[i].Length == 0 ? "—" : ((int)Blanks[i][0]).ToString("X4", System.Globalization.CultureInfo.InvariantCulture))}) не лягло порожнечею");
            Assert.Null(cell.Value.ValueString);
        }

        var text = Assert.Single(slice, c => c.Address.ColumnDefId == doc.ColumnDefIds[Blanks.Length + 1]);
        Assert.Equal(" x ", text.Value.ValueString);
        Assert.False(text.Value.IsEmpty);
    }
}
