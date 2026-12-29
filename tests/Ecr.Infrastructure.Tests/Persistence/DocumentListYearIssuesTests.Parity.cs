// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListYearIssuesTests.Parity.cs
using System.Reflection;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The list of documents and the Issues panel give the same number for every kind of issue. Both read <c>issue-kinds.json</c>: the list here, the
/// panel in <c>documentIssuesListParity.test.ts</c>.
/// </summary>
/// <remarks>Mutation: take the kinds that are no issues out of the procedure, or a submitted sheet no longer hides the missing inputs - red.</remarks>
public sealed partial class DocumentListYearIssuesTests
{
    private static readonly string[] Situations = ["open", "submitted", "emptyCell", "formulaError"];

    [Fact]
    [Trait("Requirement", "M3")]
    public async Task Every_kind_of_issue_adds_to_the_list_what_it_adds_to_the_panel()
    {
        const string Row = "R1";
        var f = await ArrangeAsync(203104, yearLayout: false);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var wrong = new List<string>();
        var asked = 0;
        Assert.All(Kinds(), k => Assert.True(
            k.TryGetProperty("list", out _) || Situations.Any(s => k.TryGetProperty(s, out _)), $"{k}: neither a situation nor \"list\", nothing checks it"));
        foreach (var kind in Kinds().Where(k => !k.TryGetProperty("list", out _)))
        {
            foreach (var situation in Situations.Where(s => kind.TryGetProperty(s, out _)))
            {
                var name = kind.GetProperty("kind").GetString()!;
                var stored = kind.TryGetProperty("stored", out var s) ? s.GetString()! : name;
                var states = new ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Period);
                await using var transaction = await db.Database.BeginTransactionAsync();
                Check(db, f, f.Period, T0, situation == "emptyCell" ? [Finding(f, EmptyRequiredCell, Row)] : []);
                if (kind.GetProperty("from").GetString() == "formula")
                {
                    db.FormulaErrors.Add(stored switch
                    {
                        FormulaError.ErrorKind => Error(f, f.Period, Row, 11),
                        FormulaError.BlockedKind => Waiting(f, f.Period, Row, 12, (f.Period - 1, "R9", 11)),
                        _ => Mark(f, stored, 12, (f.Period, Row, 11)),
                    });
                }
                else
                {
                    db.CalculationIssues.Add(new CalculationIssue(
                        f.Document.DocumentId, f.Period, f.Document.TableDefId, null, Row, 1, f.MethodologyId, run, T0, stored,
                        stored == CalculationIssue.CompositionSumKind ? "11" : "Z1", stored == CalculationIssue.CompositionSumKind ? "95" : null, 1));
                }

                if (situation == "formulaError")
                {
                    db.FormulaErrors.Add(Error(f, f.Period, Row, 11));
                }
                else if (situation == "submitted")
                {
                    states.Submit(1, T0);
                    db.ApprovalStates.Add(states);
                }

                await db.SaveChangesAsync();
                var counted = (await DocumentIssueCounts.OfDocumentsAsync(
                    db, null, null, [f.Document.DocumentId], IssueMonths.Month(f.Period), CancellationToken.None))[f.Document.DocumentId];
                await transaction.RollbackAsync();
                db.ChangeTracker.Clear();

                asked++;
                var expected = kind.GetProperty(situation);
                if ((counted.Errors, counted.Warnings) != (expected[0].GetInt32(), expected[1].GetInt32()))
                {
                    wrong.Add($"{name}, {situation}: the panel {expected}, the list [{counted.Errors}, {counted.Warnings}]");
                }
            }
        }

        Assert.True(asked > 30, $"only {asked} asked");
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    /// <summary>A kind that the program knows and the file does not is red here: what it adds to both numbers has to be decided first.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Static)]
    [Trait("Requirement", "M3")]
    public void Every_kind_of_issue_of_the_program_stands_in_the_file()
    {
        var known = Texts(typeof(ICalculationIssueStore)).Concat(Texts(typeof(ISourceIssueReader)))
            .Concat(Texts(typeof(CalculationIssue)).Except([CalculationIssue.OtherCompositions]))
            .Concat(Texts(typeof(FormulaError)))
            .Distinct().Order(StringComparer.Ordinal);

        Assert.Equal(known, Kinds().Select(k => k.GetProperty("kind").GetString()!).Order(StringComparer.Ordinal));

        static IEnumerable<string> Texts(Type type)
            => type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
                .Select(field => (string)field.GetRawConstantValue()!);
    }

    private static List<JsonElement> Kinds()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(TestFixtures.Path("issue-kinds.json")));
        return [.. file.RootElement.GetProperty("kinds").EnumerateArray().Select(k => k.Clone())];
    }
}
