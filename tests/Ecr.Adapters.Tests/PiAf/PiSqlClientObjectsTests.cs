using System.Data;
using Ecr.Adapters.PiAf;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// ✎ integ-pi-source-wizard (lane 1, AC-0/AC-1): вʼюхи й табличні функції <c>[Master].[Category]</c> з метаданих ODBC, колонки
/// з типами, текст перегляду (TOP + ORDER BY DESC, імена в дужках), власний запит лише SELECT, рядки перегляду для JSON.
/// Форми таблиць метаданих — як віддав живий PI SQL Client 11.12 (<c>GetSchema("Views"|"Columns"|"Procedures")</c>).
/// </summary>
public sealed class PiSqlClientObjectsTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Вʼюхи_лише_схеми_Category_за_іменем_без_повторів_з_пошуком()
    {
        var table = Tables(
            ("Master", "Category", "FlareEventFull_Manual_V"),
            ("Master", "Category", "FlareDailyReport_V"),
            ("Master", "Element", "ElementTemplate"),
            ("Master", "category", "FlareDailyReport_V"),
            ("Master", "Category", ""));

        var all = PiSqlClientDataSource.ReadMetadataObjects(table, SourceCatalogKinds.TemplateView, null);
        Assert.Equal(["FlareDailyReport_V", "FlareEventFull_Manual_V"], all.Select(d => d.Code));
        Assert.All(all, d => Assert.Equal(SourceCatalogKinds.TemplateView, d.Kind));
        Assert.All(all, d => Assert.Null(d.EntityPath));

        var found = PiSqlClientDataSource.ReadMetadataObjects(table, SourceCatalogKinds.TemplateView, "manual");
        Assert.Equal("FlareEventFull_Manual_V", Assert.Single(found).Code);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Табличні_функції_без_системних_схем_і_без_номера_процедури()
    {
        var table = new DataTable();
        table.Columns.Add("PROCEDURE_CAT");
        table.Columns.Add("PROCEDURE_SCHEM");
        table.Columns.Add("PROCEDURE_NAME");
        table.Rows.Add("Master", "Element", "GetSampledValues");
        table.Rows.Add("Master", "Category", "FlareByDay_F;1");

        var result = PiSqlClientDataSource.ReadMetadataObjects(table, SourceCatalogKinds.TableFunction, null);

        var item = Assert.Single(result);
        Assert.Equal("FlareByDay_F", item.Code);
        Assert.Equal(SourceCatalogKinds.TableFunction, item.Kind);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Понад_стелю_рівня_позначка_обрізання()
    {
        var rows = Enumerable.Range(0, PiAfCatalogReader.MaxNodesPerLevel + 1)
            .Select(i => ("Master", "Category", $"V{i:D5}"))
            .ToArray();

        var result = PiSqlClientDataSource.ReadMetadataObjects(Tables(rows), SourceCatalogKinds.TemplateView, null);

        Assert.Equal(PiAfCatalogReader.MaxNodesPerLevel + 1, result.Count);
        Assert.Equal(SourceCatalogKinds.Truncated, result[^1].Kind);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Колонки_вʼюхи_за_порядком_з_типом_і_порожністю()
    {
        var table = ColumnsTable();
        table.Rows.Add("Master", "Category", "FlareEventFull_Manual_V", "StartTime", "DateTime", 3, "NO", 0, DBNull.Value);
        table.Rows.Add("Master", "Category", "FlareEventFull_Manual_V", "ID", "Guid", 1, "NO", 0, DBNull.Value);
        table.Rows.Add("Master", "Category", "FlareEventFull_Manual_V", "EndTime", "DateTime", 4, "YES", 1, DBNull.Value);
        table.Rows.Add("Master", "Category", "OtherView_V", "Foreign", "String", 1, "YES", 1, DBNull.Value);
        table.Rows.Add("Master", "Element", "FlareEventFull_Manual_V", "WrongSchema", "String", 9, "YES", 1, DBNull.Value);

        var result = PiSqlClientDataSource.ReadMetadataColumns(table, "FlareEventFull_Manual_V", procedure: false);

        Assert.Equal(["ID", "StartTime", "EndTime"], result.Select(c => c.Name));
        Assert.Equal(["Guid", "DateTime", "DateTime"], result.Select(c => c.DataType));
        Assert.Equal([false, false, true], result.Select(c => c.Nullable));
        Assert.All(result, c => Assert.False(c.IsParameter));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Колонки_функції_параметри_першими_без_значення_що_повертається()
    {
        var table = ColumnsTable(procedure: true);
        table.Rows.Add("Master", "Category", "FlareByDay_F;1", "Volume", "Double", 3, "YES", 1, 3);
        table.Rows.Add("Master", "Category", "FlareByDay_F;1", "@Day", "DateTime", 1, "NO", 0, 1);
        table.Rows.Add("Master", "Category", "FlareByDay_F;1", "RETURN_VALUE", "Int32", 0, "NO", 0, 5);

        var result = PiSqlClientDataSource.ReadMetadataColumns(table, "FlareByDay_F", procedure: true);

        Assert.Equal(["Day", "Volume"], result.Select(c => c.Name));
        Assert.Equal([true, false], result.Select(c => c.IsParameter));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Перегляд_вʼюхи_TOP_і_сортування_від_найновішого_з_іменами_в_дужках()
    {
        Assert.Equal(
            "SELECT TOP 6 * FROM [Master].[Category].[FlareEventFull_Manual_V] ORDER BY [StartTime] DESC",
            PiSqlClientDataSource.PreviewViewText("FlareEventFull_Manual_V", 5, "StartTime"));
        Assert.Equal(
            "SELECT TOP 21 * FROM [Master].[Category].[a]]b]",
            PiSqlClientDataSource.PreviewViewText("a]b", 20, null));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(0)]
    [InlineData(PiSqlClientDataSource.MaxPreviewRows + 1)]
    public void Перегляд_поза_межами_рядків_відмова(int rows)
        => Assert.Throws<ArgumentOutOfRangeException>(() => PiSqlClientDataSource.PreviewViewText("V", rows, null));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Власний_запит_межі_вікна_параметрами_не_підстановкою()
    {
        var from = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var (text, values) = PiSqlClientDataSource.PreviewCommand(new SourcePreviewQuery(
            null, "SELECT * FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", null, 5, from, to));

        Assert.Equal("SELECT * FROM [Master].[Category].[V] WHERE StartTime >= ? AND StartTime < ?", text);
        Assert.Equal([from, to], values);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("DELETE FROM [Master].[Category].[V]")]
    [InlineData("SELECT 1; DROP TABLE x")]
    public void Власний_запит_не_SELECT_відмова_до_зʼєднання(string sql)
    {
        var error = Assert.Throws<BusinessRuleException>(() => PiSqlClientDataSource.PreviewCommand(
            new SourcePreviewQuery(null, sql, null, 5, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow)));

        Assert.Equal(PiSqlClientDataSource.SelectOnlyKey, error.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядки_перегляду_до_стелі_з_типами_і_значеннями_для_JSON()
    {
        var id = Guid.Parse("03c48bab-f569-11f1-b85a-ac675d0aac34");
        var start = new DateTime(2023, 2, 21, 22, 0, 0, DateTimeKind.Utc);
        var table = new DataTable();
        table.Columns.Add("ID", typeof(Guid));
        table.Columns.Add("StartTime", typeof(DateTime));
        table.Columns.Add("AdjustedV", typeof(double));
        table.Columns.Add("Area", typeof(string));
        table.Rows.Add(id, start, 12.84, DBNull.Value);
        table.Rows.Add(Guid.NewGuid(), start, 1.0, "Gas");
        table.Rows.Add(Guid.NewGuid(), start, 2.0, "Gas");

        using var reader = table.CreateDataReader();
        var preview = await PiSqlClientDataSource.ReadPreviewRowsAsync(reader, 2, CancellationToken.None);

        Assert.Equal(["ID", "StartTime", "AdjustedV", "Area"], preview.Columns.Select(c => c.Name));
        Assert.All(preview.Columns, c => Assert.False(string.IsNullOrEmpty(c.DataType)));
        Assert.Equal(2, preview.Rows.Count);
        Assert.True(preview.Truncated);
        Assert.Equal(id.ToString(), preview.Rows[0][0]);
        Assert.Equal(start, preview.Rows[0][1]);
        Assert.Equal(12.84, preview.Rows[0][2]);
        Assert.Null(preview.Rows[0][3]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядків_не_більше_за_стелю_не_обрізано()
    {
        var table = new DataTable();
        table.Columns.Add("ID", typeof(string));
        table.Rows.Add("a");

        using var reader = table.CreateDataReader();
        var preview = await PiSqlClientDataSource.ReadPreviewRowsAsync(reader, 5, CancellationToken.None);

        Assert.Single(preview.Rows);
        Assert.False(preview.Truncated);
    }

    private static DataTable Tables(params (string Cat, string Schema, string Name)[] rows)
    {
        var table = new DataTable();
        table.Columns.Add("TABLE_CAT");
        table.Columns.Add("TABLE_SCHEM");
        table.Columns.Add("TABLE_NAME");
        table.Columns.Add("TABLE_TYPE");
        foreach (var (cat, schema, name) in rows)
        {
            table.Rows.Add(cat, schema, name, "VIEW");
        }

        return table;
    }

    private static DataTable ColumnsTable(bool procedure = false)
    {
        var table = new DataTable();
        table.Columns.Add(procedure ? "PROCEDURE_CAT" : "TABLE_CAT");
        table.Columns.Add(procedure ? "PROCEDURE_SCHEM" : "TABLE_SCHEM");
        table.Columns.Add(procedure ? "PROCEDURE_NAME" : "TABLE_NAME");
        table.Columns.Add("COLUMN_NAME");
        table.Columns.Add("TYPE_NAME");
        table.Columns.Add("ORDINAL_POSITION", typeof(int));
        table.Columns.Add("IS_NULLABLE");
        table.Columns.Add("NULLABLE", typeof(short));
        table.Columns.Add("COLUMN_TYPE", typeof(short));
        return table;
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(null, null, true)]
    [InlineData("SELECT Name FROM X", null, false)]
    [InlineData(null, "SELECT Name FROM X", false)]
    [InlineData("   ", null, true)]
    public void Корінь_без_ключа_вʼюх_бере_вʼюхи_з_метаданих_а_ключ_першим(string? shared, string? own, bool fromMetadata)
    {
        // ✎ огляд #1121 LOW6: PiSqlClientCatalog.BrowseAsync додає MetadataObjects у корінь рівно за цієї умови.
        var settings = Substitute.For<ISecretProvider>();
        settings.Find(Arg.Any<string>()).Returns((string?)null);
        settings.Find(PiSqlClientDataSource.CatalogViewsQueryKey).Returns(shared);
        settings.Find(PiSqlClientDataSource.ScopedKey("FLERT", PiSqlClientDataSource.CatalogViewsQueryKey)).Returns(own);
        var adapter = new PiSqlClientDataSource(Substitute.For<ICollectionStore>(), Substitute.For<ISecretProvider>(), settings);

        Assert.Equal(fromMetadata, adapter.ReadsViewsFromMetadata("FLERT"));
    }
}
