using Ecr.Application.Common;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary><c>Content-Disposition</c> header for export files (audit 2026-11, X-1 and X-8).</summary>
/// <remarks>
/// ⛔ One place for the document and the report slice: the full name (Cyrillic, Kazakh letters) goes in <c>filename*=UTF-8''…</c>
/// (RFC 5987), and <c>filename</c> holds an ASCII fallback for clients that do not understand RFC 5987.
/// <c>File(content, type, name)</c> would give a fallback with <c>_</c> in place of every Cyrillic letter, and
/// <c>System.Net.Http.Headers</c> gives RFC 2047 for non-ASCII; hence <c>Microsoft.Net.Http.Headers</c>.
/// </remarks>
internal static class ExportAttachment
{
    /// <summary>Header value for an attachment.</summary>
    /// <param name="baseName">Base of the name without extension (may contain non-ASCII).</param>
    /// <param name="asciiDefault">ASCII base used when no printable ASCII characters remain in the name.</param>
    /// <param name="extension">Extension without the dot.</param>
    /// <returns>The <c>Content-Disposition</c> header string.</returns>
    public static string Header(string baseName, string asciiDefault, string extension)
        => new ContentDispositionHeaderValue("attachment")
        {
            FileName = $"{ExportFileName.AsciiFallback(baseName, asciiDefault)}.{extension}",
            FileNameStar = $"{baseName}.{extension}",
        }.ToString();
}
