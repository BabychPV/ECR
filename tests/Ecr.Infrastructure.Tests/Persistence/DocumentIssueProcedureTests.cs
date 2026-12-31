// tests/Ecr.Infrastructure.Tests/Persistence/DocumentIssueProcedureTests.cs
using System.Text.RegularExpressions;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// <c>18-document-issue-counts.sql</c> is the only text of the number of issues in the list. What it shares with the program - codes of rules and
/// kinds, and three parts that other commands use too - is compared here, so that a change on one side alone is red.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed partial class DocumentIssueProcedureTests(SqlServerFixture sql)
{
    private static readonly string[] SharedParts =
        [OutdatedYearResults.ApprovalsSql, OutdatedYearResults.ColumnsSql, LateRowYearResults.ApprovedBeforeRowsSql];

    /// <summary>Codes of the program that stand in the text.</summary>
    private static readonly string[] Codes =
    [
        CheckIssueCounts.EmptyRequiredInputRule, CheckIssueCounts.EmptyRequiredCellRule, ValidationMessageTemplates.UnitMore,
        FormulaErrorIssues.RuleCode, SheetMonthState.OutdatedRuleCode, CalculationIssue.YearResultHeldKind, CalculationIssue.CompositionSumKind,
        CalculationIssue.StepErrorKind, CalculationIssue.MissingInputsKind, CalculationIssue.CategoryRuleRejectedKind,
        CalculationIssue.NoMatchingRuleKind, CalculationIssue.RowInactiveKind, CalculationIssue.RegistryNoteKind, ICalculationIssueStore.YearResultOutdated,
        ICalculationIssueStore.YearResultMissing, FormulaError.ErrorKind, FormulaError.ApprovedCode, FormulaError.NotCalculatedCode,
        FormulaError.YearApprovedCode, CalculationRun.CurrentStatus,
    ];

    /// <summary>Pieces of JSON and signs, not codes.</summary>
    private static readonly string[] Signs =
        ["", ",", "/", "\\/", "0", "1", "[", "[]", "\"t\":", ",\"r\":\"", "\",\"i\":", ",\"st\":\"", "\",\"run\":"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Static)]
    public void Codes_and_shared_parts_are_those_of_the_program()
    {
        var text = Words(Comments().Replace(File.ReadAllText(ScriptPath), string.Empty));
        foreach (var part in SharedParts.Select(p => Words(Comments().Replace(p, string.Empty))))
        {
            Assert.Contains(part, text, StringComparison.Ordinal);
            text = text.Replace(part, string.Empty, StringComparison.Ordinal);
        }

        var used = Literals().Matches(text).Select(m => m.Groups[1].Value).Distinct().Except(Signs).Order(StringComparer.Ordinal);
        Assert.Equal(Codes.Distinct().Order(StringComparer.Ordinal), used);
        Assert.Contains($"@calculated tinyint = {(int)CellDataType.Calculated};", text, StringComparison.Ordinal);
        Assert.Contains($"'$.Params.{UnitLimitIssues.SharedParameter}'", text, StringComparison.Ordinal);
        Assert.Contains($"'$.Params.{UnitLimitIssues.CountParameter}'", text, StringComparison.Ordinal);
    }

    /// <summary>An update runs the script again: the text, its settings and the rights that were given stay as they are.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Script_run_again_changes_nothing()
    {
        const string State = """
            SELECT CONCAT(CONVERT(nvarchar(64), HASHBYTES('SHA2_256', m.definition), 2), N'|', m.uses_quoted_identifier, m.uses_ansi_nulls, N'|', m.object_id, N'|',
                          (SELECT COUNT(*) FROM sys.database_permissions p
                            WHERE p.major_id = m.object_id AND p.type = 'EX' AND p.state = 'G' AND p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'issue_counts_reader')))
            FROM sys.sql_modules m WHERE m.object_id = OBJECT_ID(N'doc.usp_DocumentIssueCounts');
            """;
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await RunAsync(connection, "CREATE USER issue_counts_reader WITHOUT LOGIN; GRANT EXECUTE ON OBJECT::doc.usp_DocumentIssueCounts TO issue_counts_reader;");
        try
        {
            var before = await RunAsync(connection, State);
            await RunScriptAsync(sql.ConnectionString);
            await RunScriptAsync(sql.ConnectionString);

            Assert.Equal(before, await RunAsync(connection, State));
            Assert.Contains("|11|", before, StringComparison.Ordinal);
            Assert.EndsWith("|1", before, StringComparison.Ordinal);
        }
        finally
        {
            await RunAsync(connection, "DROP USER issue_counts_reader;");
        }
    }

    /// <summary>Runs the script as the installer does.</summary>
    internal static async Task RunScriptAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var batch in SqlBatches.Split(await File.ReadAllTextAsync(ScriptPath)))
        {
            await RunAsync(connection, batch);
        }
    }

    private static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", "18-document-issue-counts.sql");

    private static async Task<string?> RunAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return await command.ExecuteScalarAsync() as string;
    }

    private static string Words(string text) => Spaces().Replace(text, " ").Trim();

    [GeneratedRegex(@"--[^\r\n]*")]
    private static partial Regex Comments();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex("N'([^']*)'")]
    private static partial Regex Literals();
}
