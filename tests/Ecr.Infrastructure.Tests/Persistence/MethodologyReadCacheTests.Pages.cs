// tests/Ecr.Infrastructure.Tests/Persistence/MethodologyReadCacheTests.Pages.cs
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <content>What the revision of the methodologies of a job costs next to the published versions of all others.</content>
public sealed partial class MethodologyReadCacheTests
{
    /// <summary>By seeks it is 94 to 120 pages for two versions with 10 formulas, 3 outputs and 3 rules each.</summary>
    private const long PagesOfTwoVersions = 300;

    private static readonly string[] MethodologyTables =
        ["Methodology", "MethodologyVersion", "MethodologyFormula", "MethodologyOutput", "MethodologyRule", "MethodologyImport"];

    /// <summary>
    /// A run asks for the revisions of its own methodologies. Versions of other methodologies are the configuration of a customer and grow for years:
    /// they are not read. Every calculation job pays this price.
    /// </summary>
    /// <remarks>
    /// Red before the fix: whole tables of outputs and rules are scanned, in the order the texts are put together. How many pages that is depends on the plan the
    /// server takes (2,200 with 1,000 other versions), so the plan is checked too.
    /// </remarks>
    [Fact]
    public async Task The_revision_of_two_versions_reads_no_version_of_others()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var own = await AddVersionsAsync(connection, transaction, 2);
        await AddVersionsAsync(connection, transaction, 1000);
        await using (var statistics = Command(connection, transaction, string.Concat(
                         MethodologyTables.Select(t => $"UPDATE STATISTICS calc.{t};"))))
        {
            await statistics.ExecuteNonQueryAsync();
        }

        // The first answer pays for the plan.
        Assert.Equal(2, (await RevisionsAsync(connection, transaction, own)).Rows);
        var before = await ReadsAsync(connection, transaction);
        Assert.Equal(2, (await RevisionsAsync(connection, transaction, own)).Rows);
        var pages = await ReadsAsync(connection, transaction) - before;

        await using (var on = Command(connection, transaction, "SET STATISTICS XML ON"))
        {
            await on.ExecuteNonQueryAsync();
        }

        var plan = (await RevisionsAsync(connection, transaction, own)).Plan;
        Assert.NotNull(plan);
        var scans = plan.Descendants()
            .Where(e => e.Name.LocalName == "RelOp" && ((string?)e.Attribute("PhysicalOp"))?.EndsWith("Index Scan", StringComparison.Ordinal) == true)
            .Select(e => e.Descendants().First(o => o.Name.LocalName == "Object"))
            .Select(o => $"{(string?)o.Attribute("Table")}.{(string?)o.Attribute("Index")}")
            .Distinct()
            .ToList();
        Assert.True(
            scans.Count == 0 && pages <= PagesOfTwoVersions,
            $"The revisions of 2 versions cost {pages} pages next to 1000 others, allowed {PagesOfTwoVersions}; read whole: {string.Join(", ", scans)}");
    }

    /// <summary>
    /// The statement of the revisions is told to seek, so without such an index it fails and no calculation job runs. Every table it names has one: the
    /// column stands first in an index without a filter. The indexes are read from the migrated database.
    /// </summary>
    /// <remarks>Mutation: name another column here, for example Code of MethodologyRule - red with the table and the column.</remarks>
    [Fact]
    public async Task Every_seek_the_revision_is_told_to_make_has_its_index()
    {
        (string Table, string Column)[] seeks =
        [
            ("Methodology", "Id"), ("MethodologyVersion", "Id"), ("MethodologyVersion", "MethodologyId"), ("MethodologyImport", "MethodologyVersionId"),
            ("MethodologyOutput", "MethodologyVersionId"), ("MethodologySubstance", "MethodologyVersionId"),
            ("MethodologyFormula", "MethodologyVersionId"), ("MethodologyRule", "MethodologyVersionId"),
        ];
        var told = ToldToSeek().Matches(MethodologyReadCache.RevisionSql).Select(m => m.Groups["table"].Value).Distinct().Order().ToList();
        Assert.Equal(seeks.Select(s => s.Table).Distinct().Order(), told);

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CONCAT(OBJECT_NAME(i.object_id), N'.', c.name)
              FROM sys.indexes AS i
              JOIN sys.index_columns AS k ON k.object_id = i.object_id AND k.index_id = i.index_id AND k.key_ordinal = 1
              JOIN sys.columns AS c ON c.object_id = k.object_id AND c.column_id = k.column_id
             WHERE OBJECT_SCHEMA_NAME(i.object_id) = N'calc' AND i.has_filter = 0 AND i.is_disabled = 0
            """;
        var indexed = new HashSet<string>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                indexed.Add(reader.GetString(0));
            }
        }

        var withoutIndex = seeks.Select(s => $"{s.Table}.{s.Column}").Where(s => !indexed.Contains(s)).ToList();
        Assert.Empty(withoutIndex);
    }

    [GeneratedRegex(@"calc\.(?<table>\w+) \w+ WITH \(FORCESEEK\)")]
    private static partial Regex ToldToSeek();

    /// <summary>Published versions, each of a methodology of its own.</summary>
    private static async Task<List<int>> AddVersionsAsync(SqlConnection connection, SqlTransaction transaction, int count)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            SET NOCOUNT ON;
            DECLARE @m TABLE (Id int PRIMARY KEY);
            DECLARE @v TABLE (Id int PRIMARY KEY, MethodologyId int);
            INSERT INTO calc.Methodology (Code, NameL10n)
            OUTPUT inserted.Id INTO @m (Id)
            SELECT TOP (@count) CONCAT(N'PG_', LEFT(REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N''), 20)), N'{"en":"invented"}'
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, PublishedAt, EffectiveFrom, ChangeReason)
            OUTPUT inserted.Id, inserted.MethodologyId INTO @v (Id, MethodologyId)
            SELECT m.Id, N'1.0', 1, 1, '2026-01-01', 1, '2026-01-01', '2026-01-01', N'test' FROM @m AS m;
            INSERT INTO calc.MethodologyFormula (MethodologyVersionId, Code, Expression)
            SELECT v.Id, CONCAT(N'F', n.n), REPLICATE(N'1', 300) FROM @v AS v CROSS JOIN (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10)) AS n (n);
            INSERT INTO calc.MethodologyOutput (MethodologyVersionId, Code, UnitId, Ordinal)
            SELECT v.Id, CONCAT(N'O', n.n), (SELECT MIN(u.Id) FROM uom.Unit AS u), n.n FROM @v AS v CROSS JOIN (VALUES (1),(2),(3)) AS n (n);
            INSERT INTO calc.MethodologyRule (MethodologyVersionId, Code, MatchJson)
            SELECT v.Id, CONCAT(N'R', n.n), N'{}' FROM @v AS v CROSS JOIN (VALUES (1),(2),(3)) AS n (n);
            SELECT v.MethodologyId FROM @v AS v ORDER BY v.MethodologyId;
            """);
        command.CommandTimeout = 120;
        command.Parameters.AddWithValue("@count", count);
        var found = new List<int>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            found.Add(reader.GetInt32(0));
        }

        return found;
    }

    /// <summary>Asks as a job does; with <c>STATISTICS XML</c> the plan follows the answer.</summary>
    private static async Task<(int Rows, XDocument? Plan)> RevisionsAsync(SqlConnection connection, SqlTransaction transaction, List<int> methodologies)
    {
        await using var command = Command(connection, transaction, MethodologyReadCache.RevisionSql);
        command.Parameters.AddWithValue("@v", 0);
        command.Parameters.Add("@m", System.Data.SqlDbType.NVarChar, -1).Value = $"[{string.Join(',', methodologies)}]";
        var rows = 0;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows++;
        }

        return (rows, await reader.NextResultAsync() && await reader.ReadAsync() ? XDocument.Parse(reader.GetString(0)) : null);
    }

    private static async Task<long> ReadsAsync(SqlConnection connection, SqlTransaction transaction)
    {
        await using var command = Command(connection, transaction, "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID");
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static SqlCommand Command(SqlConnection connection, SqlTransaction transaction, string text)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        return command;
    }
}
