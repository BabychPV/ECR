// src/Ecr.Application/Ports/IExportStore.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Ready <c>.xlsx</c> workbooks built by a background job.
/// </summary>
/// <remarks>
/// ⚠ The port exists because the export is **separated in time**: a job builds the workbook, and
/// another request picks it up — possibly on another application instance. Keeping
/// the file in the job's memory would mean it disappears with it; writing to the
/// instance's temp folder — that whoever came to pick it up does not see it.
/// <para>
/// ⛔ The lifetime is limited deliberately. A workbook is a snapshot of data at build time;
/// handed out a day later, it no longer matches the document but looks like a
/// fresh export.
/// </para>
/// </remarks>
public interface IExportStore
{
    /// <summary>Stores a ready workbook.</summary>
    /// <param name="exportId">Key named in the export job.</param>
    /// <param name="documentId">
    /// Document the workbook was built from — Q-180: without it
    /// <c>DownloadExportHandler</c> has nothing to check the project grant against
    /// on download, and protection would rest only on unpredictability
    /// <paramref name="exportId"/>.
    /// </param>
    /// <param name="ownerUserId">
    /// Who ordered the export — S6: the file is built within THEIR read bounds, and
    /// is given only to them, not to anyone with visibility of the document.
    /// </param>
    /// <param name="content">Workbook content.</param>
    /// <param name="lifetime">How long it lives.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="fileBaseName">X-1: file name base without extension; <c>null</c> — a name by document id.</param>
    public Task SaveAsync(
        string exportId, long documentId, int ownerUserId, byte[] content, TimeSpan lifetime, CancellationToken ct,
        string? fileBaseName = null);

    /// <summary>Reads a workbook; <c>null</c> — none or expired.</summary>
    /// <param name="exportId">Export key.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<ExportedBook?> FindAsync(string exportId, CancellationToken ct);
}

/// <summary>Ready workbook together with the document it was built from.</summary>
/// <param name="DocumentId">Document — needed to check the grant on download (Q-180).</param>
/// <param name="OwnerUserId">Who ordered — the only one the workbook is given to (S6).</param>
/// <param name="Content">Workbook content.</param>
/// <param name="FileBaseName">X-1: file name base; <c>null</c> — a job from before X-1.</param>
public sealed record ExportedBook(long DocumentId, int OwnerUserId, byte[] Content, string? FileBaseName = null);
