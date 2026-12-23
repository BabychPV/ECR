using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-published-template-structure-trigger: SQL written by hand can't move, remove or rename a table or a sheet of a published template
/// version. Documents of the version are calculated by this structure, so their numbers would silently mean something else.
/// </summary>
/// <remarks>Mutation proof: drop one of the two triggers, or one column of its comparison - its cases are red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-published-template-structure-trigger")]
public sealed class FrozenVersionTablesAndSheetsTriggerTests(SqlServerFixture sql)
{
    private const int TableStructure = 50006;
    private const int SheetStructure = 50007;

    /// <summary>{0} - table, {1} - sheet, {2} - sheet of a draft, {3} - draft version. Published and deprecated versions alike.</summary>
    [Theory]
    [InlineData(1, TableStructure, "UPDATE cfg.TableDef SET SheetDefId = {2} WHERE Id = {0}")]
    [InlineData(2, TableStructure, "UPDATE cfg.TableDef SET SheetDefId = {2} WHERE Id = {0}")]
    [InlineData(1, TableStructure, "UPDATE cfg.TableDef SET IsDeleted = 1 WHERE Id = {0}")]
    [InlineData(1, TableStructure, "UPDATE cfg.TableDef SET Code = N'RENAMED' WHERE Id = {0}")]
    [InlineData(1, SheetStructure, "UPDATE cfg.SheetDef SET TemplateVersionId = {3} WHERE Id = {1}")]
    [InlineData(2, SheetStructure, "UPDATE cfg.SheetDef SET TemplateVersionId = {3} WHERE Id = {1}")]
    [InlineData(1, SheetStructure, "UPDATE cfg.SheetDef SET IsDeleted = 1 WHERE Id = {1}")]
    [InlineData(1, SheetStructure, "UPDATE cfg.SheetDef SET Code = N'RENAMED' WHERE Id = {1}")]
    public async Task Structure_of_a_frozen_version_is_refused(int status, int number, string statement)
    {
        var frozen = await VersionAsync(status);
        var draft = await VersionAsync(status: 0);

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(Text(statement, frozen, draft)));

        Assert.Equal(number, error.Number);
        Assert.Contains("structurallyFrozen", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Into a frozen version: the new parent counts as well as the old one.</summary>
    [Theory]
    [InlineData(TableStructure, "UPDATE cfg.TableDef SET SheetDefId = {2} WHERE Id = {0}")]
    [InlineData(SheetStructure, "UPDATE cfg.SheetDef SET TemplateVersionId = {3}, Code = CONCAT(N'M', Id) WHERE Id = {1}")]
    public async Task Nothing_is_moved_into_a_frozen_version(int number, string statement)
    {
        var draft = await VersionAsync(status: 0);
        var frozen = await VersionAsync(status: 1);

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(Text(statement, draft, frozen)));

        Assert.Equal(number, error.Number);
    }

    /// <summary>What the product and its tools do today goes on: names, the row limit, the publication itself; a draft is free.</summary>
    [Theory]
    [InlineData(1, "UPDATE cfg.TableDef SET NameL10n = N'{{\"en\":\"Fixed\"}}', MaxDynamicRows = 900 WHERE Id = {0}")]
    [InlineData(1, "UPDATE cfg.SheetDef SET NameL10n = N'{{\"en\":\"Fixed\"}}' WHERE Id = {1}")]
    [InlineData(1, "UPDATE cfg.TemplateVersion SET Status = 2, DeprecatedAt = SYSUTCDATETIME(), DeprecatedByUserId = 1 WHERE Id = (SELECT TemplateVersionId FROM cfg.SheetDef WHERE Id = {1})")]
    [InlineData(0, "UPDATE cfg.TableDef SET SheetDefId = {2}, IsDeleted = 1, Code = CONCAT(N'M', Id) WHERE Id = {0}")]
    [InlineData(0, "UPDATE cfg.SheetDef SET TemplateVersionId = {3}, IsDeleted = 1, Code = CONCAT(N'M', Id) WHERE Id = {1}")]
    public async Task Everything_else_goes_on(int status, string statement)
    {
        var version = await VersionAsync(status);
        var draft = await VersionAsync(status: 0);

        Assert.Equal(1, await ExecuteAsync(Text(statement, version, draft)));
    }

    private static string Text(string statement, TestDocument of, TestDocument to)
        => string.Format(
            System.Globalization.CultureInfo.InvariantCulture, statement, of.TableDefId, of.SheetDefId, to.SheetDefId, to.TemplateVersionId);

    private async Task<TestDocument> VersionAsync(int status)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        if (status > 0)
        {
            await ExecuteAsync(
                "UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 "
                + $"WHERE Id = {document.TemplateVersionId}");
        }

        if (status == 2)
        {
            await ExecuteAsync(
                "UPDATE cfg.TemplateVersion SET Status = 2, DeprecatedAt = SYSUTCDATETIME(), DeprecatedByUserId = 1 "
                + $"WHERE Id = {document.TemplateVersionId}");
        }

        return document;
    }

    private async Task<int> ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return await command.ExecuteNonQueryAsync();
    }
}
