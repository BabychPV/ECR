// tests/Ecr.Api.Tests/UnitLimitsApiTests.MonthChecks.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F334: in a year document a month is refused because of its own required cells, rules and relations, not because of those of another month.</summary>
public sealed partial class UnitLimitsApiTests
{
    /// <summary>
    /// January has its number and May has none: January is submitted, May is refused and names its own cells. A project of quarters keeps each
    /// period apart, so its period is asked for every column. MUTATION: do not pass the scope on - January is refused; pass the router's answer of
    /// a year to the quarters - the last line is red.
    /// </summary>
    [Theory]
    [Trait("Requirement", "F334")]
    [InlineData(PeriodKind.Monthly, "", "5|5")]
    [InlineData(PeriodKind.Quarterly, "5|5", "1|1|5|5")]
    public async Task An_empty_required_cell_refuses_its_own_month_only(PeriodKind kind, string inJanuary, string inMay)
    {
        var year = await ArrangeYearAsync(january: 42m, may: 43m).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await db.ColumnDefs.Where(c => c.TableDefId == year.Doc.TableDefId && (c.MonthNumber == 1 || c.MonthNumber == 5))
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.IsRequired, true)).ConfigureAwait(true);
            await db.CellValues.Where(c => c.TableDefId == year.Doc.TableDefId && c.PeriodKeyValue == May).ExecuteDeleteAsync().ConfigureAwait(true);
            await db.Projects.Where(p => p.Id == year.Doc.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, kind)).ConfigureAwait(true);
            await using var session = await OpenAsync(year.Doc.DocumentId, year.User).ConfigureAwait(true);

            await SameInBothAsync(session, year, May, "ECR-CELL-0422", inMay).ConfigureAwait(true);
            await SameInBothAsync(session, year, January, "ECR-CELL-0422", inJanuary).ConfigureAwait(true);
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [year.Doc.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The same for the inputs a methodology of the table can't do without. MUTATION: the submission or the check without <c>Answers</c> -
    /// January is refused, or names the cells of May.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F334")]
    public async Task An_empty_input_of_a_methodology_refuses_its_own_month_only()
    {
        var year = await ArrangeYearAsync(january: 42m, may: 43m).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await db.CellValues.Where(c => c.TableDefId == year.Doc.TableDefId && c.PeriodKeyValue == May).ExecuteDeleteAsync().ConfigureAwait(true);
            var methodology = new Methodology(EcrCode.Create($"MC_{Guid.NewGuid():N}"[..20]), Name("Month checks"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(true);
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now);
            version.Publish(2, "month checks", new DateOnly(2026, 1, 1), testsPassed: true, Now);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync().ConfigureAwait(true);
            db.MethodologyRules.Add(new MethodologyRule(version.Id, EcrCode.Create("ALL"), "{}", 100));
            foreach (var month in new[] { 1, 5 })
            {
                db.MethodologyRequiredInputs.Add(
                    new MethodologyRequiredInput(version.Id, year.Doc.MonthColumnDefIds[month - 1], RequiredInputSeverity.Block, hint: null));

                // The months are calculated: a month without numbers is refused before its inputs are looked at.
                var run = new CalculationRun(
                    year.Doc.ProjectId, 202600 + month, triggeredByUserId: null, DateTime.UtcNow.AddMinutes(1), year.Doc.DocumentId);
                run.Complete("Succeeded", DateTime.UtcNow.AddMinutes(2), "{}", errorMessage: null);
                run.MakeCurrent();
                db.CalculationRuns.Add(run);
            }

            db.CalculationBindings.Add(new CalculationBinding(year.Doc.TableDefId, year.Doc.ColumnDefIds[0], methodology.Id, "tons", "{}"));
            await db.SaveChangesAsync().ConfigureAwait(true);
            await using var session = await OpenAsync(year.Doc.DocumentId, year.User).ConfigureAwait(true);

            await SameInBothAsync(session, year, May, "ECR-CALC-0437", "5|5").ConfigureAwait(true);
            await SameInBothAsync(session, year, January, "ECR-CALC-0437", "").ConfigureAwait(true);
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [year.Doc.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>The number of May breaks a rule of the row: May is refused by it, January goes. The number of January does the opposite.</summary>
    [Theory]
    [Trait("Requirement", "F334")]
    [InlineData(42, 43, January)]
    [InlineData(43, 42, May)]
    public async Task A_broken_rule_refuses_its_own_month_only(int january, int may, int submitted)
    {
        var year = await ArrangeYearAsync(january, may).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            foreach (var month in new[] { 1, 5 })
            {
                // The second row holds 870 in both months, so only the number of the first one can break it.
                db.ValidationRules.Add(new ValidationRule(
                    year.Doc.TableDefId, EcrCode.Create($"NOT43_{month}"), ValidationSeverity.Error, scope: 1,
                    $"[{year.MonthCodes[month]}] <> 43", Name("Not 43")));
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
            await using var session = await OpenAsync(year.Doc.DocumentId, year.User).ConfigureAwait(true);

            var refused = submitted == January ? May : January;
            await RefusedByAsync(session, year, refused, $"NOT43_{refused % 100}").ConfigureAwait(true);
            await RefusedByAsync(session, year, submitted, null).ConfigureAwait(true);
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [year.Doc.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A relation compares the numbers of May in two tables of the sheet; they differ, so May is refused and January goes. One that compares
    /// January with May belongs to both months.
    /// </summary>
    [Theory]
    [Trait("Requirement", "F334")]
    [InlineData(5, 5, false)]
    [InlineData(1, 5, true)]
    public async Task A_difference_of_a_relation_refuses_the_months_it_compares(int left, int right, bool januaryRefused)
    {
        var year = await ArrangeYearAsync(january: 42m, may: 43m).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            // Another table of the sheet with one row and 44 in May: no number of the first table is equal to it.
            var builder = new TestDocumentBuilder(sql.ConnectionString);
            var other = await builder.AddTableAsync(
                year.Doc, TableLayoutKind.MonthsInColumns, monthColumns: 12, columnCount: 1, rowCount: 1).ConfigureAwait(true);
            var otherInMay = await builder.AddPeriodInstanceAsync(other, new PeriodKey(May)).ConfigureAwait(true);
            var compared = other.MonthColumnDefIds[right - 1];
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(May), otherInMay.RowIds[0], compared), other.TableDefId, new CellValueData { ValueNumeric = 44m }));

            var code = $"R{Guid.NewGuid():N}"[..12].ToUpperInvariant();
            var rightCode = await db.ColumnDefs.Where(c => c.Id == compared).Select(c => c.Code).SingleAsync().ConfigureAwait(true);
            var relation = new TableRelationDef(
                EcrCode.Create(code), year.Doc.TableDefId, other.TableDefId, TableRelationKind.Check, """{"keys":[]}""");
            relation.Update(
                year.Doc.TableDefId, other.TableDefId, TableRelationKind.Check, relation.MatchJson,
                JsonSerializer.Serialize(new
                {
                    left = year.MonthCodes[left], right = rightCode, tolerance = "0", toleranceKind = "abs", severity = "Block",
                }),
                0, true);
            db.TableRelations.Add(relation);
            await db.SaveChangesAsync().ConfigureAwait(true);
            await using var session = await OpenAsync(year.Doc.DocumentId, year.User).ConfigureAwait(true);

            await RefusedByAsync(session, year, May, $"REL-{code}").ConfigureAwait(true);
            await RefusedByAsync(session, year, January, januaryRefused ? $"REL-{code}" : null).ConfigureAwait(true);
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [year.Doc.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>The check names what refuses the submission: the months of the empty cells, one for each row.</summary>
    private static async Task SameInBothAsync(Session session, Year year, int period, string rule, string months)
    {
        List<string> expected = [.. months.Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Select(m => year.MonthCodes[int.Parse(m, System.Globalization.CultureInfo.InvariantCulture)]).Order(StringComparer.Ordinal)];
        using var check = await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = period }).ConfigureAwait(false);
        Assert.Equal(expected, ColumnsOf(check, rule));

        using var submission = await session.PostAsync(
            expected.Count == 0 ? HttpStatusCode.NoContent : HttpStatusCode.UnprocessableEntity, "submit", Sheet(year.Doc, period: period))
            .ConfigureAwait(false);
        if (expected.Count > 0)
        {
            Assert.Equal(expected, ColumnsOf(submission, rule));
        }
    }

    private static List<string> ColumnsOf(JsonDocument answer, string rule)
        => [.. answer.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("ruleCode").GetString() == rule)
            .Select(m => m.GetProperty("columnCode").GetString()!).Order(StringComparer.Ordinal)];

    private static async Task RefusedByAsync(Session session, Year year, int period, string? rule)
    {
        using var check = await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = period }).ConfigureAwait(false);
        List<string?> expected = rule is null ? [] : [rule];
        Assert.Equal(expected, RulesOf(check));

        using var submission = await session.PostAsync(
            rule is null ? HttpStatusCode.NoContent : HttpStatusCode.UnprocessableEntity, "submit", Sheet(year.Doc, period: period))
            .ConfigureAwait(false);
        if (rule is not null)
        {
            Assert.Equal(expected, RulesOf(submission));
        }
    }

    private static List<string?> RulesOf(JsonDocument answer)
        => [.. answer.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("ruleCode").GetString()).Distinct()];
}
