using Ecr.Application.Common;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary><c>Content-Disposition</c> header for export files (audit 2026-11, X-1 and X-8).</summary>
/// <remarks>
/// ⛔ Одне місце для документа і зрізу звіту: повне ім'я (кирилиця, казахські літери) — у <c>filename*=UTF-8''…</c>
/// (RFC 5987), а в <c>filename</c> — ASCII-запасне для клієнтів, що RFC 5987 не розуміють.
/// <c>File(content, type, name)</c> дав би запасне з <c>_</c> замість кожної кириличної літери, а
/// <c>System.Net.Http.Headers</c> — RFC 2047 для не-ASCII; тому <c>Microsoft.Net.Http.Headers</c>.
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
