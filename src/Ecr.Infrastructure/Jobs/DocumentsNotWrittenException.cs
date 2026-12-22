using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Collected values could not be written into some documents; the other documents of the job are written.</summary>
/// <param name="documents">All of these documents, by the key people know them by.</param>
/// <param name="causes">Why they could not be written, the first document first; there is at least one.</param>
public sealed class DocumentsNotWrittenException(IReadOnlyList<string> documents, IReadOnlyList<Exception> causes)
    : EcrException(
        SafeErrorText.CodeOf(causes[0]),
        $"Collected values were not written into {documents.Count.ToString(CultureInfo.InvariantCulture)} document(s): {List(documents)}"
        + $" ({SafeErrorText.CodeOf(causes[0])}). The other documents are written.",
        new Dictionary<string, object?>
        {
            ["messageKey"] = CoverageDetails.DocumentsNotWrittenKey,
            ["count"] = documents.Count.ToString(CultureInfo.InvariantCulture),
            ["documents"] = List(documents),
            ["code"] = SafeErrorText.CodeOf(causes[0]),
        })
{
    /// <summary>How many documents the text names; the count says how many there are.</summary>
    public const int Named = 10;

    /// <summary>
    /// Why the documents could not be written: the job is repeated when one of them is worth it, or a first document that can
    /// never be written would take the repeat from the others.
    /// </summary>
    public IReadOnlyList<Exception> Causes { get; } = causes;

    private static string List(IReadOnlyList<string> documents)
        => JobProgressMessageCodec.Shorten(
            string.Join(", ", documents.Take(Named)) + (documents.Count > Named ? ", …" : string.Empty), MaxListLength);

    /// <summary>The journal keeps 1,000 characters of the whole message.</summary>
    private const int MaxListLength = 600;
}
