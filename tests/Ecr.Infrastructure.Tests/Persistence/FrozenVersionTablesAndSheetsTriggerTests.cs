using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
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
    private const int ColumnStructure = 50001;
    private const int RowStructure = 50002;
    private const int Dependency = 50008;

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

    /// <summary>The month of a column says which month its number belongs to: it is part of the structure like its type; a removed column is no more there.</summary>
    [Theory]
    [InlineData(1, "IsMonthColumn = 1, MonthNumber = 3")]
    [InlineData(2, "IsMonthColumn = 1, MonthNumber = 3")]
    [InlineData(1, "MonthNumber = 4")]
    [InlineData(1, "IsDeleted = 1")]
    [InlineData(2, "IsDeleted = 1")]
    public async Task Month_and_removal_of_a_column_of_a_frozen_version_are_refused(int status, string change)
    {
        var frozen = await VersionAsync(status);

        var error = await Assert.ThrowsAsync<SqlException>(
            () => ExecuteAsync($"UPDATE cfg.ColumnDef SET {change} WHERE Id = {frozen.ColumnDefIds[1]}"));

        Assert.Equal(ColumnStructure, error.Number);
        Assert.Contains("structurallyFrozen", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A row is removed from a draft only, like a column, a table and a sheet.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Removal_of_a_row_of_a_frozen_version_is_refused(int status)
    {
        var frozen = await VersionAsync(status);

        var error = await Assert.ThrowsAsync<SqlException>(
            () => ExecuteAsync($"UPDATE cfg.RowDef SET IsDeleted = 1, DeletedAt = SYSUTCDATETIME() WHERE TableDefId = {frozen.TableDefId}"));

        Assert.Equal(RowStructure, error.Number);
        Assert.Contains("structurallyFrozen", error.Message, StringComparison.Ordinal);
    }

    /// <summary>What a formula of a frozen version reads is written by the publication only. {0} - formula, {1} - its table.</summary>
    [Theory]
    [InlineData(1, "UPDATE cfg.FormulaDependency SET RowKey = N'OTHER' WHERE FormulaDefId = {0}")]
    [InlineData(2, "UPDATE cfg.FormulaDependency SET RowKey = N'OTHER' WHERE FormulaDefId = {0}")]
    [InlineData(1, "UPDATE cfg.FormulaDependency SET PeriodOffset = -1 WHERE FormulaDefId = {0}")]
    [InlineData(1, "DELETE FROM cfg.FormulaDependency WHERE FormulaDefId = {0}")]
    [InlineData(2, "DELETE FROM cfg.FormulaDependency WHERE FormulaDefId = {0}")]
    [InlineData(1, "INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, RowKey, SortOrder) VALUES (0, {0}, 0, {1}, N'R2', 9)")]
    public async Task Dependencies_of_a_frozen_version_are_refused(int status, string statement)
    {
        var (frozen, formula) = await VersionWithFormulaAsync(status);

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            string.Format(System.Globalization.CultureInfo.InvariantCulture, statement, formula, frozen.TableDefId)));

        Assert.Equal(Dependency, error.Number);
        Assert.Contains("structurallyFrozen", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// One statement over formulas of two versions, one of them frozen: refused as a whole, and an edge is moved neither out of a frozen version
    /// nor into it. {0} - formula of the frozen version, {1} - formula of a draft, {2} - table of the frozen version, {3} - table of the draft.
    /// </summary>
    [Theory]
    [InlineData(1, "UPDATE cfg.FormulaDependency SET FormulaDefId = {1} WHERE FormulaDefId = {0}")]
    [InlineData(2, "UPDATE cfg.FormulaDependency SET FormulaDefId = {1} WHERE FormulaDefId = {0}")]
    [InlineData(1, "UPDATE cfg.FormulaDependency SET FormulaDefId = {0} WHERE FormulaDefId = {1}")]
    [InlineData(2, "UPDATE cfg.FormulaDependency SET FormulaDefId = {0} WHERE FormulaDefId = {1}")]
    [InlineData(1, "UPDATE cfg.FormulaDependency SET FormulaDefId = CASE FormulaDefId WHEN {0} THEN {1} ELSE {0} END WHERE FormulaDefId IN ({0}, {1})")]
    [InlineData(1, "UPDATE cfg.FormulaDependency SET RowKey = N'OTHER' WHERE FormulaDefId IN ({0}, {1})")]
    [InlineData(1, "DELETE FROM cfg.FormulaDependency WHERE FormulaDefId IN ({0}, {1})")]
    [InlineData(2, "DELETE FROM cfg.FormulaDependency WHERE FormulaDefId IN ({0}, {1})")]
    [InlineData(1, "INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, RowKey, SortOrder) VALUES (0, {1}, 0, {3}, N'R2', 9), (0, {0}, 0, {2}, N'R2', 9)")]
    public async Task Edges_of_a_frozen_version_and_of_a_draft_in_one_statement_are_refused(int status, string statement)
    {
        var (frozen, formula) = await VersionWithFormulaAsync(status);
        var (draft, draftFormula) = await VersionWithFormulaAsync(status: 0);
        var edges = $"SELECT COUNT(*) FROM cfg.FormulaDependency WHERE RowKey = N'R1' AND FormulaDefId IN ({formula}, {draftFormula})";

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(string.Format(
            System.Globalization.CultureInfo.InvariantCulture, statement, formula, draftFormula, frozen.TableDefId, draft.TableDefId)));

        Assert.Equal(Dependency, error.Number);
        Assert.Equal(
            "What a formula of a published or withdrawn template version reads (cfg.FormulaDependency) cannot be changed [ECR-TMPL-0409 structurallyFrozen]. "
            + "Create a draft from this version (CloneFrom), change the draft and publish it.",
            error.Message);
        Assert.Equal(2, await ScalarAsync(edges));
    }

    /// <summary>Nothing is changed, nothing is refused: a statement without rows, a value written over itself, an edge moved between drafts.</summary>
    [Fact]
    public async Task A_statement_that_changes_no_edge_of_a_frozen_version_goes_on()
    {
        var (_, formula) = await VersionWithFormulaAsync(status: 1);
        var (_, one) = await VersionWithFormulaAsync(status: 0);
        var (_, two) = await VersionWithFormulaAsync(status: 0);

        Assert.Equal(0, await ExecuteAsync($"UPDATE cfg.FormulaDependency SET RowKey = N'OTHER' WHERE FormulaDefId = {formula} AND Id < 0"));
        Assert.Equal(0, await ExecuteAsync($"DELETE FROM cfg.FormulaDependency WHERE FormulaDefId = {formula} AND Id < 0"));
        Assert.Equal(1, await ExecuteAsync($"UPDATE cfg.FormulaDependency SET RowKey = RowKey WHERE FormulaDefId = {formula}"));
        Assert.Equal(1, await ExecuteAsync($"UPDATE cfg.FormulaDependency SET FormulaDefId = {two} WHERE FormulaDefId = {one}"));
    }

    /// <summary>Tables of a frozen version and of a draft in one statement, and sheets likewise. {0}, {1} - tables, {2}, {3} - sheets.</summary>
    [Theory]
    [InlineData(1, TableStructure, "UPDATE cfg.TableDef SET IsDeleted = 1 WHERE Id IN ({0}, {1})")]
    [InlineData(2, TableStructure, "UPDATE cfg.TableDef SET IsDeleted = 1 WHERE Id IN ({0}, {1})")]
    [InlineData(1, SheetStructure, "UPDATE cfg.SheetDef SET IsDeleted = 1 WHERE Id IN ({2}, {3})")]
    [InlineData(2, SheetStructure, "UPDATE cfg.SheetDef SET IsDeleted = 1 WHERE Id IN ({2}, {3})")]
    public async Task Structure_of_a_frozen_version_and_of_a_draft_in_one_statement_is_refused(int status, int number, string statement)
    {
        var frozen = await VersionAsync(status);
        var draft = await VersionAsync(status: 0);

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(string.Format(
            System.Globalization.CultureInfo.InvariantCulture, statement, frozen.TableDefId, draft.TableDefId, frozen.SheetDefId, draft.SheetDefId)));

        Assert.Equal(number, error.Number);
        Assert.Contains("structurallyFrozen", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A draft is free: month, dependencies.</summary>
    [Fact]
    public async Task Month_and_dependencies_of_a_draft_are_free()
    {
        var (draft, formula) = await VersionWithFormulaAsync(status: 0);

        Assert.Equal(1, await ExecuteAsync($"UPDATE cfg.ColumnDef SET IsMonthColumn = 1, MonthNumber = 3 WHERE Id = {draft.ColumnDefIds[1]}"));
        Assert.Equal(1, await ExecuteAsync($"UPDATE cfg.FormulaDependency SET RowKey = N'OTHER' WHERE FormulaDefId = {formula}"));
        Assert.Equal(1, await ExecuteAsync($"DELETE FROM cfg.FormulaDependency WHERE FormulaDefId = {formula}"));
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

    private async Task<(TestDocument Document, int FormulaId)> VersionWithFormulaAsync(int status)
    {
        var formula = 0;
        var document = await VersionAsync(status, async draft =>
        {
            await using var db = sql.CreateContext();
            var definition = new FormulaDef(draft.TableDefId, FormulaScope.Column, "[C1]", ExpressionDialect.Template);
            definition.AssignColumn(draft.ColumnDefIds[2]);
            db.FormulaDefs.Add(definition);
            await db.SaveChangesAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                definition.Id, 0, draft.TableDefId, "R1", draft.ColumnDefIds[0], null, null, 0));
            await db.SaveChangesAsync();
            formula = definition.Id;
        });
        return (document, formula);
    }

    private async Task<TestDocument> VersionAsync(int status, Func<TestDocument, Task>? whileDraft = null)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        if (whileDraft is not null)
        {
            await whileDraft(document);
        }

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

    private async Task<int> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return (int)(await command.ExecuteScalarAsync())!;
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
