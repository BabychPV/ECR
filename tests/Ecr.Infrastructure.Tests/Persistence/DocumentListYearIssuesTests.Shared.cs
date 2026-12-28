using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The list and the Issues panel let the same check decide about a number shared by the year. Both read <c>shared-number-checks.json</c>: the list
/// here, the panel in <c>GetValidationResultHandlerTests</c>.
/// </summary>
public sealed partial class DocumentListYearIssuesTests
{
    /// <summary>Names of the cases.</summary>
    public static TheoryData<string> SharedCases() => [.. SharedNumberCases.Names()];

    /// <remarks>Mutation: order the months by the id of the check in the procedure - "one time, the later month is saved first" and "the last check is saved first" are red.</remarks>
    [Theory]
    [MemberData(nameof(SharedCases))]
    [Trait("Requirement", "F03")]
    public async Task The_same_check_decides_about_a_shared_number_as_in_the_panel(string name)
    {
        var (checks, errors, warnings) = SharedNumberCases.Of(name);
        foreach (var withCounts in new[] { true, false })
        {
            var f = await ArrangeAsync(202601, yearLayout: true);
            await f.Builder.AddPeriodAsync(f.Document, new PeriodKey(202602));
            await using var db = f.Builder.CreateContext();
            var store = new ValidationResultStore(db);
            foreach (var check in checks)
            {
                var findings = check.Rows.Select(r => Finding(f, UnitLimitIssues.RuleCode, r.Row, r.Severity) with
                {
                    Params = new Dictionary<string, string>
                    {
                        [UnitLimitIssues.SharedParameter] = f.Document.SheetDefId.ToString(CultureInfo.InvariantCulture),
                    },
                }).ToList();
                var counts = CheckIssueCounts.Of(findings, new Dictionary<int, int> { [f.Document.TableDefId] = f.Document.SheetDefId });
                await store.SaveAsync(
                    new ValidationSummary(
                        f.Document.DocumentId, 202600 + check.Month, T0.AddHours(check.At), 1, 0, 0, JsonSerializer.Serialize(findings))
                    {
                        IssueCounts = withCounts ? counts : null,
                    },
                    CancellationToken.None);
                await db.SaveChangesAsync();
            }

            Assert.Equal((errors, warnings), await RowAsync(f, year: 2026));

            // The panel reads the check of a month from the store: of two at one time the same one.
            foreach (var last in checks.GroupBy(c => c.Month).Select(g => g.Last()))
            {
                var read = await store.GetLatestAsync(f.Document.DocumentId, 202600 + last.Month, CancellationToken.None);
                var found = JsonSerializer.Deserialize<List<ValidationMessage>>(read!.MessagesJson)!;
                Assert.Equal(last.Rows, found.Select(m => (m.RowKey!, m.Severity)));
            }
        }
    }
}
