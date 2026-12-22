using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Notifications;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Registries, table instances, permit groups, sources and column renames are read whole: what a limit cut was a value that
/// a calculation, a permit sheet or a collection did not find, without a word.
/// </summary>
/// <remarks>One item more than the old limit. The rows carry a tag of their own and are deleted after.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "integ-silent-read-limits")]
public sealed class DictionariesAreReadWholeTests(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly string _tag = "RW" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => ExecuteAsync($"""
        DELETE r FROM cfg.ColumnRename AS r JOIN cfg.ColumnDef AS c ON c.Id = r.FromColumnDefId WHERE c.Code LIKE N'{_tag}%';
        DELETE FROM cfg.ColumnDef WHERE Code LIKE N'{_tag}%';
        DECLARE @versions TABLE (Id int NOT NULL);
        INSERT INTO @versions (Id) SELECT s.TemplateVersionId FROM cfg.SheetDef AS s WHERE s.Code = N'{_tag}_S';
        DELETE FROM cfg.TableDef WHERE Code = N'{_tag}_CHAIN';
        DELETE FROM cfg.SheetDef WHERE Code = N'{_tag}_S';
        DELETE FROM cfg.TemplateVersion WHERE Id IN (SELECT Id FROM @versions);
        DELETE i FROM doc.TableInstance AS i JOIN cfg.TableDef AS t ON t.Id = i.TableDefId WHERE t.Code LIKE N'{_tag}%';
        DELETE FROM cfg.TableDef WHERE Code LIKE N'{_tag}[_]T%';
        DELETE FROM cfg.PermitGroup WHERE Code LIKE N'{_tag}%';
        DELETE e FROM dic.RegistryEntry AS e JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId WHERE d.Code LIKE N'{_tag}%';
        DELETE FROM cfg.RegistryDef WHERE Code LIKE N'{_tag}%';
        DELETE FROM ext.DataSource WHERE Code LIKE N'{_tag}%';
        DELETE r FROM cfg.SheetGroupRule AS r WHERE r.SheetGroup = N'{_tag}';
        DELETE FROM cfg.SheetDef WHERE SheetGroup = N'{_tag}';
        DELETE FROM cfg.ReportDataset WHERE Code LIKE N'{_tag}%';
        """);

    [Fact]
    public async Task Every_entry_of_a_registry_is_read()
    {
        const int Entries = 50_001;
        await ExecuteAsync($"""
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'{_tag}', {Name});
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, Ordinal, CreatedAt, CreatedByUserId)
            SELECT d.Id, CONCAT(N'E', n.N), {Name}, n.N, SYSUTCDATETIME(), 1
              FROM cfg.RegistryDef AS d CROSS JOIN {Numbers(Entries)} WHERE d.Code = N'{_tag}'
            """);

        await using var db = sql.CreateContext();
        var registry = await db.RegistryDefs.Where(d => d.Code == _tag).Select(d => d.Id).SingleAsync();
        var entries = await new RegistryStore(db).ListEntriesAsync(registry, CancellationToken.None);

        Assert.Equal((Entries, "E50001"), (entries.Count, entries[^1].Code));
    }

    [Fact]
    public async Task Every_table_of_a_document_month_is_read()
    {
        const int Tables = 1_001;
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await ExecuteAsync($"""
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
            SELECT t.SheetDefId, CONCAT(N'{_tag}_T', n.N), t.NameL10n, 1000 + n.N, t.LayoutKind, t.RowMode
              FROM cfg.TableDef AS t CROSS JOIN {Numbers(Tables)} WHERE t.Id = {doc.TableDefId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {doc.PeriodKey.Value}, NEXT VALUE FOR doc.TableInstanceSeq, {doc.DocumentId}, t.Id, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM cfg.TableDef AS t WHERE t.Code LIKE N'{_tag}[_]T%'
            """);

        await using var db = sql.CreateContext();
        var store = new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(DateTime.UtcNow));
        var month = await store.GetTableInstancesAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
        var months = await store.GetTableInstancesOfPeriodsAsync(doc.DocumentId, [doc.PeriodKey.Value], CancellationToken.None);

        // One more: the table the document was built with.
        Assert.Equal((Tables + 1, Tables + 1), (month.Count, months[doc.PeriodKey.Value].Count));
    }

    [Fact]
    public async Task Every_permit_group_is_in_the_snapshot()
    {
        const int Groups = 5_001;
        await ExecuteAsync($"""
            INSERT INTO cfg.RegistryDef (Code, NameL10n) SELECT CONCAT(N'{_tag}_', n.N), {Name} FROM {Numbers(Groups)};
            INSERT INTO cfg.PermitGroup (Code, NameL10n, DescriptionL10n, RegistryDefId, CreatedAt, CreatedByUserId, UpdatedAt, UpdatedByUserId)
            SELECT d.Code, d.NameL10n, d.NameL10n, d.Id, SYSUTCDATETIME(), 1, SYSUTCDATETIME(), 1
              FROM cfg.RegistryDef AS d WHERE d.Code LIKE N'{_tag}%'
            """);

        await using var db = sql.CreateContext();
        var mine = await db.RegistryDefs.Where(d => d.Code.StartsWith(_tag)).Select(d => d.Id).ToListAsync();
        var store = new PermitGroupStore(db);
        var snapshot = await store.LoadSnapshotAsync(CancellationToken.None);
        var listed = await store.ListAsync(CancellationToken.None);

        Assert.Equal(Groups, mine.Count);
        Assert.Empty(mine.Except(snapshot.Items.Select(i => i.GroupRegistryDefId)));
        Assert.Empty(mine.Except(listed.Select(g => g.RegistryDefId)));
    }

    [Fact]
    public async Task Every_data_source_is_listed()
    {
        const int Sources = 501;
        await ExecuteAsync($"""
            INSERT INTO ext.DataSource (Code, NameL10n, Transport, Endpoint, SecretName)
            SELECT CONCAT(N'{_tag}_', n.N), {Name}, 1, N'https://pi.example/piwebapi', N'secret' FROM {Numbers(Sources)}
            """);

        await using var db = sql.CreateContext();
        var rows = await new DataSourceStore(db).ListAsync(CancellationToken.None);

        Assert.Equal(Sources, rows.Count(r => r.Source.Code.ToString().StartsWith(_tag, StringComparison.Ordinal)));
    }

    /// <summary>A group of sheets that goes into a document as a whole: the check stopped at 500 sheets of the version.</summary>
    [Fact]
    public async Task A_missing_sheet_of_a_large_group_is_reported()
    {
        const int Sheets = 501;
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await ExecuteAsync($"""
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal, SheetGroup)
            SELECT {doc.TemplateVersionId}, CONCAT(N'{_tag}_G', n.N), {Name}, 1000 + n.N, N'{_tag}' FROM {Numbers(Sheets)};
            INSERT INTO cfg.SheetGroupRule (TemplateVersionId, SheetGroup, RuleKind) VALUES ({doc.TemplateVersionId}, N'{_tag}', 0)
            """);

        await using var db = sql.CreateContext();
        var group = await db.SheetDefs.Where(s => s.SheetGroup == _tag).OrderBy(s => s.Id).Select(s => s.Id).ToListAsync();
        var store = new DocumentStore(db);

        // All but the last one, which the check did not see.
        var violations = await store.ValidateCompositionAsync(doc.TemplateVersionId, [.. group.Take(Sheets - 1)], CancellationToken.None);

        Assert.Equal(_tag, Assert.Single(violations).SheetGroup);
        Assert.Empty(await store.ValidateCompositionAsync(doc.TemplateVersionId, group, CancellationToken.None));
    }

    [Fact]
    public async Task Every_report_data_set_is_listed()
    {
        const int Datasets = 501;
        await ExecuteAsync($"""
            INSERT INTO cfg.ReportDataset (Code, NameL10n) SELECT CONCAT(N'{_tag}_', n.N), {Name} FROM {Numbers(Datasets)}
            """);

        await using var db = sql.CreateContext();
        var listed = await new ReportDatasetStore(db).ListAsync(templateCode: null, includeArchived: true, CancellationToken.None);

        Assert.Equal(Datasets, listed.Count(d => d.Code.StartsWith(_tag, StringComparison.Ordinal)));
    }

    /// <summary>Renames decide whether a data set is published over a table whose columns changed their names.</summary>
    [Fact]
    public async Task Every_rename_of_a_table_is_known_to_a_report_data_set()
    {
        const int Renames = 5_001;
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await ExecuteAsync($"""
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
            SELECT {doc.TableDefId}, CONCAT(N'{_tag}', side.S, n.N), {Name}, 1000 + side.O * {Renames} + n.N, 2
              FROM {Numbers(Renames)} CROSS JOIN (VALUES (N'_A', 0), (N'_B', 1)) AS side (S, O);
            INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId)
            SELECT a.Id, b.Id
              FROM cfg.ColumnDef AS a
              JOIN cfg.ColumnDef AS b ON b.TableDefId = a.TableDefId AND b.Code = REPLACE(a.Code, N'{_tag}_A', N'{_tag}_B')
             WHERE a.TableDefId = {doc.TableDefId} AND a.Code LIKE N'{_tag}[_]A%'
            """);

        await using var db = sql.CreateContext();
        var key = await (
                from table in db.TableDefs
                join sheet in db.SheetDefs on table.SheetDefId equals sheet.Id
                join template in db.Templates on doc.TemplateId equals template.Id
                where table.Id == doc.TableDefId
                select new { Template = template.Code, Sheet = sheet.Code, Table = table.Code })
            .SingleAsync();
        var renames = await new ReportDatasetStore(db).ColumnRenamesAsync(key.Template, key.Sheet, key.Table, CancellationToken.None);

        Assert.Equal(Renames, renames.Count);
    }

    /// <summary>What a deletion is decided by: the last state here is an approved month, the reason to refuse.</summary>
    [Fact]
    public async Task Every_sheet_state_of_a_document_is_read_before_it_is_deleted()
    {
        const int States = 10_001;
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await ExecuteAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status)
            SELECT {doc.DocumentId}, {doc.SheetDefId}, 100000 + n.N, CASE WHEN n.N = {States} THEN 2 ELSE 0 END
              FROM {Numbers(States)} ORDER BY n.N
            """);

        try
        {
            await using var db = sql.CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var facts = await new DocumentDeletionStore(db).LockWorkflowFactsAsync(doc.DocumentId, CancellationToken.None);

            Assert.Equal(States, facts.SheetStates.Count);
            Assert.Contains(facts.SheetStates, s => s.PeriodKey == 100000 + States);
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId}");
        }
    }

    /// <summary>A channel beyond the limit got no messages, and nothing said so.</summary>
    [Fact]
    public async Task Every_notification_channel_gets_its_messages()
    {
        const int Channels = 201;
        await using var db = sql.CreateContext();
        var added = Enumerable.Range(1, Channels)
            .Select(i => new NotificationChannel(
                NotificationChannelKind.Smtp, $"{_tag}_{i}", "{}", DateTime.UtcNow, null))
            .ToList();
        db.NotificationChannels.AddRange(added);
        await db.SaveChangesAsync();
        try
        {
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var plan = await new NotificationDispatchStore(db, memory).GetPlanAsync(CancellationToken.None);
            var listed = await new NotificationStore(db).ListChannelsAsync(CancellationToken.None);

            var ids = added.ConvertAll(c => c.Id);
            Assert.Empty(ids.Except(plan.Channels.Select(c => c.Id)));
            Assert.Empty(ids.Except(listed.Select(c => c.Id)));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM sys_ecr.NotificationChannel WHERE Name LIKE N'{_tag}[_]%'");
        }
    }

    /// <summary>A column renamed in every version: the walk stopped after eight steps and lost the oldest versions.</summary>
    [Fact]
    public async Task A_long_chain_of_column_renames_is_walked_to_its_first_version()
    {
        const int Versions = 12;
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var columns = new List<int>();
        await using (var db = sql.CreateContext())
        {
            for (var i = 0; i < Versions; i++)
            {
                var number = i.ToString(CultureInfo.InvariantCulture);
                var version = new TemplateVersion(doc.TemplateId, $"C{number}", 1, DateTime.UtcNow);
                db.TemplateVersions.Add(version);
                await db.SaveChangesAsync();
                var sheet = new SheetDef(version.Id, EcrCode.Create($"{_tag}_S"), Text("Chain"), 1);
                db.SheetDefs.Add(sheet);
                await db.SaveChangesAsync();
                var table = new TableDef(
                    sheet.Id, EcrCode.Create($"{_tag}_CHAIN"), Text("Chain"), 1,
                    Domain.Enums.TableLayoutKind.Static, Domain.Enums.TableRowMode.Fixed);
                db.TableDefs.Add(table);
                await db.SaveChangesAsync();
                var column = new ColumnDef(
                    table.Id, EcrCode.Create($"{_tag}_{number}"), Text("Chain"), 1, Domain.Enums.CellDataType.Decimal);
                db.ColumnDefs.Add(column);
                await db.SaveChangesAsync();
                if (columns.Count > 0)
                {
                    db.ColumnRenames.Add(new ColumnRename(columns[^1], column.Id));
                }

                columns.Add(column.Id);
            }

            // A loop in the data: the walk still ends (the loop is deleted with the rest).
            db.ColumnRenames.Add(new ColumnRename(columns[^1], columns[0]));
            await db.SaveChangesAsync();
        }

        await using var read = sql.CreateContext();
        var lineage = await new ColumnPathMapper(read).LineageAsync([columns[^1]], documentId: null, CancellationToken.None);

        Assert.Equal(columns.Order(), lineage[columns[^1]]);
    }

    private const string Name = "CONCAT(NCHAR(123), N'\"en\":\"Whole\"', NCHAR(125))";

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static string Numbers(int count) =>
        $"(SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n";

    private async Task ExecuteAsync(string text)
    {
        await using var db = sql.CreateContext();
        await using var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
#pragma warning disable CA2100 // Text of this file, with a tag made here.
        command.CommandText = text;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }
}
