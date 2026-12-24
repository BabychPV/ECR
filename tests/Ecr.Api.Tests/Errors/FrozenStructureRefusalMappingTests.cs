using System.Globalization;
using System.Reflection;
using Ecr.Api.Errors;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests.Errors;

/// <summary>
/// The refusal of the triggers of <c>10-triggers.sql</c> is the answer 409 of a published version (what, why, clone the version), not an
/// internal error. The handlers refuse earlier; this is for a path that would not.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-published-template-structure-trigger")]
public sealed class FrozenStructureRefusalMappingTests(SqlServerFixture sql)
{
    /// <summary>{0} - table, {1} - sheet, {2} - column.</summary>
    [Theory]
    [InlineData(50001, "UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE Id = {2}")]
    [InlineData(50002, "UPDATE cfg.RowDef SET RowKey = CONCAT(N'X', Id) WHERE TableDefId = {0}")]
    [InlineData(50006, "UPDATE cfg.TableDef SET IsDeleted = 1 WHERE Id = {0}")]
    [InlineData(50007, "UPDATE cfg.SheetDef SET IsDeleted = 1 WHERE Id = {1}")]
    public async Task The_refusal_of_the_database_is_the_answer_of_a_published_version(int number, string statement)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}");
        var text = string.Format(
            CultureInfo.InvariantCulture, statement, document.TableDefId, document.SheetDefId, document.ColumnDefIds[1]);

        var refusal = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(text));

        Assert.Equal(number, refusal.Number);
        foreach (var exception in new Exception[] { refusal, new DbUpdateException("save failed", refusal) })
        {
            var (status, code, message, details) = Map(exception);
            Assert.Equal(StatusCodes.Status409Conflict, status);
            Assert.Equal("ECR-TMPL-0409", code);
            Assert.Equal("err.ECR-TMPL-0409.frozenByDatabase", details!["messageKey"]);
            Assert.DoesNotContain("cfg.", message, StringComparison.Ordinal);
        }
    }

    /// <summary>Another refusal of the database stays what it was.</summary>
    [Fact]
    public async Task Another_error_of_the_database_is_no_published_version()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        var other = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync("THROW 50999, N'other', 1;"));

        Assert.Equal(StatusCodes.Status500InternalServerError, Map(other).Status);
    }

    private static (int Status, string Code, string Message, IReadOnlyDictionary<string, object?>? Details) Map(Exception exception)
        => ((int, string, string, IReadOnlyDictionary<string, object?>?))typeof(ExceptionHandlingMiddleware)
            .GetMethod("Map", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [exception])!;
}
