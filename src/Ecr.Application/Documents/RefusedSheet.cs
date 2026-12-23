using System.Globalization;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>fx-names-in-refusals: the name of the sheet a refusal is about, as the person sees it in the document.</summary>
/// <remarks>
/// ⛔ Only after the check that the person may see the sheet: a name must not tell more than the refusal itself. Read only when
/// something is refused, one statement.
/// </remarks>
public static class RefusedSheet
{
    /// <summary>Puts the name of the sheet beside its number.</summary>
    /// <param name="details">Details of the refusal; <c>sheetDefId</c> is added too.</param>
    /// <param name="documents">Documents.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="sheetCopyId">Copy; <c>null</c> - the original.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<Dictionary<string, object?>> NameAsync(
        Dictionary<string, object?> details, IDocumentStore documents, long documentId, int sheetDefId, long? sheetCopyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(details);
        details["sheetDefId"] = sheetDefId.ToString(CultureInfo.InvariantCulture);
        if (await OfAsync(documents, documentId, sheetDefId, sheetCopyId, ct).ConfigureAwait(false) is { } name)
        {
            details[MessageNames.SheetName] = name;
        }

        return details;
    }

    /// <summary>Name of the sheet in the document; <c>null</c> - there is none.</summary>
    /// <param name="documents">Documents.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="sheetCopyId">Copy; <c>null</c> - the original.</param>
    /// <param name="ct">Cancellation.</param>
    public static Task<LocalizedText?> OfAsync(
        IDocumentStore documents, long documentId, int sheetDefId, long? sheetCopyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documents);

        return documents.FindSheetDisplayNameAsync(documentId, sheetDefId, sheetCopyId, ct);
    }
}
