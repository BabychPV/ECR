using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Collected values could not be written into some documents; the other documents of the job are written.</summary>
/// <param name="documents">All of these documents, by the key people know them by.</param>
/// <param name="cause">Why the first of them could not be written; it decides whether the job is worth repeating.</param>
public sealed class DocumentsNotWrittenException(IReadOnlyList<string> documents, Exception cause)
    : EcrException(
        SafeErrorText.CodeOf(cause),
        $"Collected values were not written into {documents.Count.ToString(CultureInfo.InvariantCulture)} document(s): {List(documents)}"
        + $" ({SafeErrorText.CodeOf(cause)}). The other documents are written.",
        new Dictionary<string, object?>
        {
            ["messageKey"] = CoverageDetails.DocumentsNotWrittenKey,
            ["count"] = documents.Count.ToString(CultureInfo.InvariantCulture),
            ["documents"] = List(documents),
            ["code"] = SafeErrorText.CodeOf(cause),
        })
{
    /// <summary>How many documents the text names; the count says how many there are.</summary>
    public const int Named = 10;

    /// <summary>Why the first document could not be written.</summary>
    public Exception Cause { get; } = cause;

    private static string List(IReadOnlyList<string> documents)
        => JobProgressMessageCodec.Shorten(
            string.Join(", ", documents.Take(Named)) + (documents.Count > Named ? ", …" : string.Empty), MaxListLength);

    /// <summary>The journal keeps 1,000 characters of the whole message.</summary>
    private const int MaxListLength = 600;
}
