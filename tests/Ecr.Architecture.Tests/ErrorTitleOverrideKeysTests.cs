using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// T3-07: <c>ExceptionHandlingMiddleware.LocalizedTitleAsync</c> бере заголовок із ключа
/// <c>&lt;messageKey&gt;.title</c> РАНІШЕ за <c>err.&lt;код&gt;</c>. Тож будь-який сідовий ключ
/// <c>err.*.title</c> мовчки перекриває заголовок відповідного кидка. Перелік таких ключів — явний:
/// новий ключ із цим закінченням називається тут поіменно, а не з'являється випадково.
/// Мутація: додати в сід <c>err.X.y.title</c> без запису тут — тест червоний.
/// </summary>
public sealed partial class ErrorTitleOverrideKeysTests
{
    private const string SeedFile = SeedSql.DisplayPath;

    private static readonly string[] Allowed =
    [
        "err.ECR-TMPL-0409.relationCodeTaken.title",
        "err.ECR-TMPL-0409.templateCodeTaken.title",
        // R5-E1 / E1-04: загальний err.ECR-SYS-0503 — «Система виконує архівацію»; для тимчасового
        // збою БД (503 з Retry-After) потрібен власний заголовок, тож перекриття задумане.
        "err.ECR-SYS-0503.databaseBusy.title",
        // The generic err.ECR-INT-0422 title is "The data source request cannot be processed"; a row that was added in one document is
        // refused before any source is asked, so that title is wrong: the override is intended.
        "err.ECR-INT-0422.bindingDocumentRow.title",
        // R6-X5 / X5-01: загальний err.ECR-USR-0409 — «User name already in use»; для Windows-входу з ім'ям,
        // зайнятим записом з іншим SID, і для зайнятого SID він бреше, тож перекриття задумане.
        "err.ECR-USR-0409.windowsSidMismatch.title",
        "err.ECR-USR-0409.windowsSidTaken.title",
        // land-doc-delete-closed-period AC-0: загальний err.ECR-DOC-0409 — «The document is submitted»; для видалення документа з
        // даними закритого періоду він бреше, тож перекриття задумане.
        "err.ECR-DOC-0409.deleteClosedPeriod.title",
        // fx-doc-workflow-ux AC-4 (A-11): та сама причина — чернетка з історією погодження (повернена) не «подана».
        "err.ECR-DOC-0409.deleteHasHistory.title",
        // F82: the common title of ECR-UOM-0422 speaks of a conversion; the limits of a unit have nothing to do with one.
        "err.ECR-UOM-0422.limits.title",
        // F384: the common titles of these codes speak of the composition of a document and of a submitted one, not of a stand-in.
        "err.ECR-DOC-0422.standInIsOwner.title",
        "err.ECR-DOC-0422.standInNamesSelf.title",
        "err.ECR-DOC-0422.standInDays.title",
        "err.ECR-DOC-0422.standInPast.title",
        "err.ECR-DOC-0422.standInTooLong.title",
        "err.ECR-DOC-0422.standInNoDocuments.title",
        "err.ECR-DOC-0422.standInTooManyDocuments.title",
        "err.ECR-DOC-0409.standInOver.title",
        "err.ECR-DOC-0404.standIn.title",
        "err.ECR-DOC-0409.standInEnded.title",
        "err.ECR-DOC-0409.standInOverlap.title",
        "err.ECR-DOC-0409.standInStale.title",
        "err.ECR-DOC-0422.standInArchived.title",
        "err.ECR-DOC-0422.standInNotHere.title",
        "err.ECR-DOC-0422.standInOtherDocuments.title",
        "err.ECR-DOC-0422.standInOwnerNoRole.title",
        "err.ECR-DOC-0422.standInPersonInvalid.title",
        "err.ECR-ACCS-0403.standInForbidden.title",
        "err.ECR-ACCS-0403.standInApprovalForbidden.title",
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Ключі_err_title_у_сіді_лише_з_переліку()
    {
        // A key that the catalogue only removes from installed databases overrides nothing.
        var text = RemovedKeys().Replace(SeedSql.Text, string.Empty);

        var found = TitleOverrideKey().Matches(text)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        // ⛔ Порожня множина = регулярка не збіглася, а не «усе гаразд».
        Assert.Contains("err.ECR-TMPL-0409.relationCodeTaken.title", found);
        Assert.Contains("err.ECR-TMPL-0409.templateCodeTaken.title", found);

        var unexpected = found.Except(Allowed, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        Assert.True(
            unexpected.Count == 0,
            "Ключі err.*.title у сіді перекривають заголовок кидка з відповідним messageKey: "
            + string.Join(", ", unexpected)
            + ". Додай їх до Allowed, якщо перекриття задумане.");
    }

    [GeneratedRegex(@"N'(err\.[^']+\.title)'")]
    private static partial Regex TitleOverrideKey();

    [GeneratedRegex(@"^INSERT INTO #UiRemoved\b.*?^GO\b", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex RemovedKeys();
}
