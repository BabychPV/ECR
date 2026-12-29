// src/Ecr.Application/Workflow/SourceMonthApprovalCheck.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;

namespace Ecr.Application.Workflow;

/// <summary>
/// B80 (N2b, R3.1 A3): відмова подання й затвердження аркуша споживача, поки місяць документа-джерела не затверджено
/// (<see cref="ISourceMonthApprovalGate"/>) — той самий код <c>ECR-SUB-4221</c>, що й інші ділові відмови подання
/// (валідація, застарілі методології, C-1), свій <c>messageKey</c>.
/// </summary>
public static class SourceMonthApprovalCheck
{
    /// <summary>Ключ каталогу відмови.</summary>
    public const string MessageKey = "err.ECR-SUB-4221.sourceMonthNotApproved";

    /// <summary>The same for a reader who may not open the source document: the month and whom to ask.</summary>
    public const string HiddenMessageKey = "err.ECR-SUB-4221.sourceMonthNotApprovedHidden";

    /// <summary>✎ hse400-direct-ref P1 (AC-4): ключ каталогу «у проєкті немає документа-джерела (HSE400)».</summary>
    public const string ProjectMissingMessageKey = "err.ECR-SUB-4221.sourceProjectMissing";

    /// <summary>Кидає <see cref="BusinessRuleException"/>, якщо ворота називають незатверджений місяць джерела.</summary>
    /// <param name="gate">Ворота; <c>null</c> (тестові фабрики обробників) — перевірки немає.</param>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKey">Період аркуша.</param>
    /// <param name="action">Назва дії для тексту в журналі («Подання», «Затвердження»).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="maySeeSource">Whether the reader may open the source document (its id); <c>null</c> - no, it is not named.</param>
    public static async Task EnsureApprovedAsync(
        ISourceMonthApprovalGate? gate, long documentId, int periodKey, string action, CancellationToken ct,
        Func<long, CancellationToken, Task<bool>>? maySeeSource = null)
    {
        var refusal = await FindAsync(gate, documentId, periodKey, action, ct, maySeeSource).ConfigureAwait(false);
        if (refusal is not null)
        {
            throw refusal;
        }
    }

    /// <summary>
    /// ✎ validate-submit-parity: та сама відмова, що кидає <see cref="EnsureApprovedAsync"/>, але БЕЗ кидання — «Перевірити»
    /// показує її знахідкою. <c>null</c> — ворота немає або місяць джерела затверджено.
    /// </summary>
    public static async Task<BusinessRuleException?> FindAsync(
        ISourceMonthApprovalGate? gate, long documentId, int periodKey, string action, CancellationToken ct,
        Func<long, CancellationToken, Task<bool>>? maySeeSource = null)
    {
        if (gate is null)
        {
            return null;
        }

        var missing = await gate.FindUnapprovedSourceMonthAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (missing is null)
        {
            return null;
        }

        // ✎ hse400-direct-ref P1 (AC-4, P-1130-HSE400-NOSRC): у проєкті споживача немає HSE400 за рік — блок подання.
        if (missing.SourceProjectMissing)
        {
            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{action} неможливе: у проєкті {missing.SourceProjectCode} немає документа {missing.SourceDocumentKey} за {missing.SourcePeriodKey / 100} рік."),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = ProjectMissingMessageKey,
                    ["projectCode"] = missing.SourceProjectCode,
                    ["template"] = missing.SourceDocumentKey,
                    ["year"] = (missing.SourcePeriodKey / 100).ToString(CultureInfo.InvariantCulture),
                });
        }

        if (maySeeSource is null || !await maySeeSource(missing.SourceDocumentId, ct).ConfigureAwait(false))
        {
            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                string.Create(CultureInfo.InvariantCulture, $"{action}: period {missing.SourcePeriodKey} of a source document is not approved yet."),
                new Dictionary<string, object?>(KindOf(missing))
                {
                    ["messageKey"] = HiddenMessageKey,
                    ["sourcePeriodKey"] = missing.SourcePeriodKey.ToString(CultureInfo.InvariantCulture),
                });
        }

        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{action} неможливе: місяць {missing.SourcePeriodKey} документа-джерела {missing.SourceDocumentId} ще не затверджено."),
            new Dictionary<string, object?>(KindOf(missing))
            {
                ["messageKey"] = MessageKey,
                ["sourceDocumentId"] = missing.SourceDocumentId.ToString(CultureInfo.InvariantCulture),
                ["sourcePeriodKey"] = missing.SourcePeriodKey.ToString(CultureInfo.InvariantCulture),
                ["sourceProjectCode"] = missing.SourceProjectCode,
                ["sourceDocumentKey"] = missing.SourceDocumentKey,
            });
    }

    /// <summary>What says whether 202602 is a month or a quarter; nothing when the gate does not know it.</summary>
    private static Dictionary<string, object?> KindOf(UnapprovedSourceMonth missing)
        => missing.SourcePeriodKind is { } kind
            ? new(StringComparer.Ordinal) { [Localization.UiStringResolver.PeriodKindDetail] = kind.ToString() }
            : [];
}
