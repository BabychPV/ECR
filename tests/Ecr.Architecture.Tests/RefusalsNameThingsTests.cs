// tests/Ecr.Architecture.Tests/RefusalsNameThingsTests.cs
using System.Text.RegularExpressions;
using Ecr.Application.Errors;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// J02, J03, J04: the sentence of a refusal calls a permit by its number, its state and a right by their names and a project by its name, in
/// the language of the reader, and says what to do next. The seeded catalogue and the error pipeline of the product, no database.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage1)]
[Trait(TestCategories.Category, TestCategories.Architecture)]
public sealed partial class RefusalsNameThingsTests
{
    private const string Id = "90412";

    [Theory]
    [Trait("Finding", "J04")]
    [InlineData("err.ECR-PRM-4096.changed")]
    [InlineData("err.ECR-PRM-4096.notEditable")]
    [InlineData("err.ECR-PRM-4096.notDraft")]
    [InlineData("err.ECR-PRM-4096.notActive")]
    [InlineData("err.ECR-PRM-4096.notRenewable")]
    [InlineData("err.ECR-PRM-4096.inUse")]
    [InlineData("err.ECR-PRM-4092.overlap")]
    [InlineData("err.ECR-PRM-4095.number")]
    public async Task A_permit_is_named_by_its_number_and_its_state_by_its_label(string key)
    {
        foreach (var language in RefusalSentences.Languages)
        {
            var sentence = await SentenceAsync(
                key,
                language,
                ("id", Id), ("otherId", Id), ("number", "P-7"), ("status", "Draft"), ("count", "3"), ("typeCode", "TYPE-A"), ("validFrom", "2026-01-01"));

            Assert.Contains("P-7", sentence, StringComparison.Ordinal);
            Assert.DoesNotContain(Id, sentence, StringComparison.Ordinal);
            if (key.EndsWith(".notDraft", StringComparison.Ordinal) || key.EndsWith(".notActive", StringComparison.Ordinal))
            {
                Assert.Contains(Text(language, "permits.state.Draft"), sentence, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [Trait("Finding", "J03")]
    [InlineData("err.ECR-AUTH-0403.permission")]
    [InlineData("err.ECR-ACCS-0403.permission")]
    [InlineData("err.ECR-AUTH-0403.jobNotYours")]
    public async Task A_right_is_named_with_its_code_and_the_person_reads_whom_to_ask(string key)
    {
        foreach (var language in RefusalSentences.Languages)
        {
            var sentence = await SentenceAsync(key, language, ("permission", "Document.View"));

            Assert.Contains($"{Text(language, "permission.Document.View")} (Document.View)", sentence, StringComparison.Ordinal);
            Assert.Contains(Administrator(language), sentence, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A right the catalogue has no name for keeps its code; nothing is lost.</summary>
    [Fact]
    [Trait("Finding", "J03")]
    public async Task A_right_without_a_name_keeps_its_code()
    {
        var sentence = await SentenceAsync("err.ECR-AUTH-0403.permission", "en", ("permission", "Nobody.Named"));

        Assert.Contains("Nobody.Named", sentence, StringComparison.Ordinal);
        Assert.DoesNotContain("(Nobody.Named)", sentence, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Finding", "J02")]
    [InlineData("err.ECR-AUTH-0403.noProjectGrant")]
    [InlineData("err.ECR-AUTH-0403.noProjectWriteGrant")]
    [InlineData("err.ECR-AUTH-0403.noProjectManageGrant")]
    public async Task A_project_is_named_when_the_refusal_has_the_name_and_numbered_otherwise(string key)
    {
        foreach (var language in RefusalSentences.Languages)
        {
            var named = await SentenceAsync(key, language, ("projectId", Id), ("projectName", "North field"));
            var numbered = await SentenceAsync(key, language, ("projectId", Id));

            Assert.Contains("North field", named, StringComparison.Ordinal);
            Assert.DoesNotContain(Id, named, StringComparison.Ordinal);
            Assert.Contains(Id, numbered, StringComparison.Ordinal);
            Assert.Contains(Administrator(language), numbered, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The number or code of a project, a source entity, a sheet, a table or a column gives way to its name (<c>MessageNames.NameOf</c>), often
    /// several words: in the middle of a sentence it needs quotes, else "Project Project A is archived". A table and its column stand in one pair.
    /// </summary>
    /// <remarks>Mutation: take the quotes away in one language of one text - red with its key.</remarks>
    [Theory]
    [Trait("Finding", "J02")]
    [InlineData("{projectId}")]
    [InlineData("{sourceEntityId}")]
    [InlineData("{sheetDefId}")]
    [InlineData("{tableDefId}")]
    [InlineData("{columnDefId}")]
    [InlineData("{tableCode}")]
    [InlineData("{columnCode}")]
    [InlineData("{targetColumn}")]
    public void A_name_that_takes_the_place_of_a_number_stands_in_quotes(string parameter)
    {
        var bare = new List<string>();
        var seen = 0;
        foreach (var language in RefusalSentences.Languages)
        {
            foreach (var (key, text) in RefusalSentences.Catalog(language).Strings.Where(s => s.Key.StartsWith("err.", StringComparison.Ordinal)))
            {
                if (parameter == "{tableCode}" && key == TablesInAList)
                {
                    continue;
                }

                var quoted = Quoted().Matches(text);
                for (var at = text.IndexOf(parameter, StringComparison.Ordinal); at >= 0; at = text.IndexOf(parameter, at + 1, StringComparison.Ordinal))
                {
                    seen++;
                    if (!quoted.Any(q => q.Index < at && at < q.Index + q.Length))
                    {
                        bare.Add($"{key} ({language}): {text}");
                    }
                }
            }
        }

        Assert.True(seen > 0, $"No refusal has {parameter}: nothing was compared.");
        Assert.True(bare.Count == 0, string.Join(Environment.NewLine, bare));
    }

    /// <summary>Its <c>tableCode</c> can be a list of tables (<c>MonthInputAliasesHandler</c>): one pair of quotes around a list would read as one name.</summary>
    private const string TablesInAList = "err.ECR-TMPL-0422.monthInputAliasInvalid";

    /// <summary>What stands in quotes and holds nothing but parameters and the dots between them.</summary>
    [GeneratedRegex("""(?:"\{\w+\}(?:\.\{\w+\})*"|\u00ab\{\w+\}(?:\.\{\w+\})*\u00bb)""")]
    private static partial Regex Quoted();

    /// <summary>The refusals that name a sheet in a period: the state by its label and the period as the screens call it.</summary>
    [Theory]
    [Trait("Finding", "G01-E5")]
    [InlineData("err.ECR-DOC-0409.rekeyLocked")]
    [InlineData("err.ECR-DOC-0409.deleteNotDraft")]
    public async Task A_sheet_is_named_with_its_state_and_its_period(string key)
    {
        foreach (var language in RefusalSentences.Languages)
        {
            var sentence = await SentenceAsync(
                key,
                language,
                ("reason", "Approved"), ("sheetDefId", Id), ("sheetName", "Sheet A"), ("periodKey", "209903"), ("periodKind", "Monthly"));

            Assert.Contains("Sheet A", sentence, StringComparison.Ordinal);
            Assert.Contains(Text(language, "status.sheet.Approved"), sentence, StringComparison.Ordinal);
            Assert.Contains(Text(language, "periods.month.3"), sentence, StringComparison.Ordinal);
            Assert.DoesNotContain("209903", sentence, StringComparison.Ordinal);
        }
    }

    [Theory]
    [Trait("Finding", "G01-E8")]
    [InlineData("err.ECR-CALC-0422.resultsTooLarge")]
    [InlineData("err.ECR-CALC-4222.inputCellsOverBudget")]
    public async Task A_refusal_about_too_much_data_has_no_number_of_a_document_or_a_table(string key)
    {
        foreach (var language in RefusalSentences.Languages)
        {
            var sentence = await SentenceAsync(
                key,
                language,
                ("documentId", Id), ("documentKey", "DOC-A"), ("tableInstanceId", Id), ("periodKey", "209903"), ("periodKind", "Monthly"),
                ("code", "METHOD_A"), ("cells", "6"), ("limit", "5"), ("max", "7"));

            Assert.DoesNotContain(Id, sentence, StringComparison.Ordinal);
            Assert.DoesNotContain("209903", sentence, StringComparison.Ordinal);
            Assert.DoesNotContain("{", sentence, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Finding", "G01-E9")]
    public async Task The_declared_unit_of_a_source_is_named_by_its_code()
    {
        foreach (var language in RefusalSentences.Languages)
        {
            var sentence = await SentenceAsync(
                "err.ECR-INT-0422.sourceUnitMismatch",
                language,
                ("sourcePath", "TAG-A"), ("actualUnitCode", "t"), ("declaredUnitId", Id), ("declaredUnitCode", "kg"));

            Assert.Contains("kg", sentence, StringComparison.Ordinal);
            Assert.DoesNotContain(Id, sentence, StringComparison.Ordinal);
        }
    }

    [Theory]
    [Trait("Finding", "G01-E10")]
    [InlineData("Approve", "Read", "editAssign.level.Approve", "editAssign.level.Read")]
    [InlineData("Manage", "None", "enum.grantLevel.Manage", "editAssign.level.None")]
    public async Task A_level_is_named_by_its_label(string level, string own, string levelLabel, string ownLabel)
    {
        foreach (var language in RefusalSentences.Languages)
        {
            var sentence = await SentenceAsync(
                "err.ECR-ACCS-0403.editAssignmentLevelAboveOwn", language, ("level", level), ("ownLevel", own));

            Assert.Contains(Text(language, levelLabel), sentence, StringComparison.Ordinal);
            Assert.Contains($"({Text(language, ownLabel)})", sentence, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Finding", "G01-E10")]
    public async Task Two_steps_with_one_role_are_named_without_the_number_of_the_role()
    {
        foreach (var language in RefusalSentences.Languages)
        {
            var sentence = await SentenceAsync(
                "err.ECR-DOC-0422.approvalRouteConsecutiveRole", language, ("stepA", "3"), ("stepB", "4"), ("roleId", Id));

            Assert.Contains("3", sentence, StringComparison.Ordinal);
            Assert.DoesNotContain(Id, sentence, StringComparison.Ordinal);
            Assert.DoesNotContain("{", sentence, StringComparison.Ordinal);
        }
    }

    /// <summary>A reason stored before an update is read with the text of today, and has only the parameters it was stored with.</summary>
    [Fact]
    [Trait("Finding", "J16")]
    public async Task A_job_reason_stored_before_the_update_shows_no_raw_parameter()
    {
        foreach (var language in RefusalSentences.Languages)
        {
            var sentence = await SentenceAsync("err.ECR-JOB-0409.projectMonthsNotQueued", language, ("projectId", Id), ("documents", "3"));

            Assert.Contains("3", sentence, StringComparison.Ordinal);
            Assert.DoesNotContain("{", sentence, StringComparison.Ordinal);
        }
    }

    /// <summary>The mail to the owner of the project: the way out, no number of an error of the server.</summary>
    [Theory]
    [Trait("Finding", "H03")]
    [InlineData("notifications.archiveTransfer.failedInUse.body")]
    [InlineData("notifications.archiveTransfer.failedLostKey.body")]
    [InlineData("notifications.archiveTransfer.restoreDeferredHeld.body")]
    public void The_mail_about_a_failed_move_has_words_in_each_language(string key)
    {
        foreach (var language in RefusalSentences.Languages)
        {
            Assert.True(RefusalSentences.Catalog(language).Strings.TryGetValue(key, out var text), $"{key} ({language}) is not in the seed.");
            Assert.Contains("{projects}", text, StringComparison.Ordinal);
            Assert.DoesNotContain("{reason}", text, StringComparison.Ordinal);
            Assert.Contains(Administrator(language), text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string Text(string language, string key) => RefusalSentences.Catalog(language).Strings[key];

    private static string Administrator(string language) => language switch
    {
        "ru" => "\u0430\u0434\u043c\u0438\u043d\u0438\u0441\u0442\u0440\u0430\u0442\u043e\u0440",
        "kz" => "\u04d9\u043a\u0456\u043c\u0448\u0456",
        _ => "administrator",
    };

    private static Task<string> SentenceAsync(string key, string language, params (string Name, string Value)[] parameters)
    {
        var details = parameters.ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal);
        details["messageKey"] = key;
        return RefusalSentences.OfAsync(new BusinessRuleException("ECR-TEST-0422", RefusalSentences.Raw, details), language);
    }
}
