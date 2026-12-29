using System.Globalization;
using System.Text;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F10, B12: <c>rpt.fn_PermitColumnsNow</c> says under which column the permit changes of an earlier version lie after the moves of the project. More
/// than one move, two columns that change places and a code given to another column cannot be told by the code alone.
/// </summary>
/// <remarks>Everything is made in one transaction and taken back; the names exist nowhere else.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Finding", "B12")]
public sealed class PermitColumnsNowTests(SqlServerFixture sql)
{
    /// <summary>The project stands on the last version; its months before lie on the earlier ones.</summary>
    /// <param name="versions">Permit columns of the table in each version: versions by ";", columns by ",".</param>
    /// <param name="renames">What the moves kept: "version.column>version.column", by ";".</param>
    /// <param name="expected">Column of an earlier version = column of today, "-" - today has none.</param>
    [Theory]
    [InlineData("P;P2;P3", "1.P>2.P2;2.P2>3.P3", "1.P=P3;2.P2=P3")]
    [InlineData("P;P2;P2", "1.P>2.P2", "1.P=P2;2.P2=P2")]
    [InlineData("A,B;A,B", "1.A>2.B;1.B>2.A", "1.A=B;1.B=A")]
    [InlineData("P;P,P_OLD", "1.P>2.P_OLD", "1.P=P_OLD")]
    [InlineData("P;P2;P", "1.P>2.P2;2.P2>3.P", "1.P=P;2.P2=P")]
    [InlineData("P;P2;X", "1.P>2.P2", "1.P=-;2.P2=-")]
    public async Task A_permit_column_of_an_earlier_version_is_found_by_the_renames(string versions, string renames, string expected)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var columns = versions.Split(';').Select(v => v.Split(',')).ToList();
        var script = new StringBuilder();
        script.AppendLine(CultureInfo.InvariantCulture, $"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            DECLARE @at datetime2(3) = '2026-01-10', @template int, @project int, @registry int, @version int, @table int;
            DECLARE @made TABLE (V int, Code nvarchar(64), Id int);
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'PN{tag}', @names); SET @registry = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (@registry, N'E', @names, @at, 1);
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'PN{tag}', @names, @at, 1); SET @template = SCOPE_IDENTITY();
            """);
        for (var v = 1; v <= columns.Count; v++)
        {
            script.AppendLine(CultureInfo.InvariantCulture, $"""
                INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId, Layout) VALUES (@template, N'{v}', 0, @at, 1, 0); SET @version = SCOPE_IDENTITY();
                INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@version, N'S', @names, 1);
                INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (SCOPE_IDENTITY(), N'T', @names, 1, 0, 0); SET @table = SCOPE_IDENTITY();
                """);
            foreach (var (code, no) in columns[v - 1].Select((code, no) => (code, no)))
            {
                script.AppendLine(CultureInfo.InvariantCulture, $"""
                    INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId) VALUES (@table, N'{code}', @names, {no + 1}, 5, @registry);
                    INSERT INTO @made VALUES ({v}, N'{code}', SCOPE_IDENTITY());
                    """);
            }
        }

        // The function answers only while there is a permit change at all.
        script.AppendLine(CultureInfo.InvariantCulture, $"""
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @at, PublishedByUserId = 1 WHERE TemplateId = @template;
            INSERT INTO doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
            SELECT N'PN{tag}', @names, '20260101', '20261231', @version, 0, PeriodPolicyId, TimeZoneId, 1 FROM doc.Project WHERE Id = {document.ProjectId};
            SET @project = SCOPE_IDENTITY();
            INSERT INTO doc.ProjectTemplateVersion (ProjectId, FromPeriodKey, TemplateVersionId, TemplateId)
            SELECT @project, 202600 + CAST(v.Version AS int), v.Id, @template FROM cfg.TemplateVersion AS v
             WHERE v.TemplateId = @template
               AND NOT EXISTS (SELECT 1 FROM doc.ProjectTemplateVersion AS x WHERE x.ProjectId = @project AND x.TemplateVersionId = v.Id);
            INSERT INTO doc.PermitSegment (DocumentId, TableDefId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedAt, CreatedByUserId)
            SELECT {document.DocumentId}, @table, N'R', (SELECT MAX(Id) FROM @made), '2026-02-10', Id, @at, 1 FROM dic.RegistryEntry WHERE RegistryDefId = @registry;
            """);
        foreach (var pair in renames.Split(';').Select(r => r.Split('>')))
        {
            var from = pair[0].Split('.');
            var to = pair[1].Split('.');
            script.AppendLine(CultureInfo.InvariantCulture, $"""
                INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal)
                SELECT f.Id, t.Id, 0 FROM @made AS f JOIN @made AS t ON t.V = {to[0]} AND t.Code = N'{to[1]}' WHERE f.V = {from[0]} AND f.Code = N'{from[1]}';
                INSERT INTO cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId)
                SELECT f.Id, t.Id, @project FROM @made AS f JOIN @made AS t ON t.V = {to[0]} AND t.Code = N'{to[1]}' WHERE f.V = {from[0]} AND f.Code = N'{from[1]}';
                """);
        }

        script.AppendLine("""
            SELECT CONCAT(f.V, N'.', f.Code, N'=', ISNULL(t.Code, N'-'))
              FROM rpt.fn_PermitColumnsNow() AS k
              JOIN @made AS f ON f.Id = k.ColumnDefId
              LEFT JOIN @made AS t ON t.Id = k.NowColumnDefId
             WHERE k.ProjectId = @project
             ORDER BY f.V, f.Code;
            """);

        Assert.Equal(expected.Split(';'), await RolledBackAsync(script.ToString()));
    }

    private async Task<List<string>> RolledBackAsync(string script)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = script;
        command.CommandTimeout = 300;
        command.Parameters.AddWithValue("@names", "{}");
        var lines = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }
        }

        await transaction.RollbackAsync();
        return lines;
    }
}
