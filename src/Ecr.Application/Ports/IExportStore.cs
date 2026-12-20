// src/Ecr.Application/Ports/IExportStore.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Готові книги <c>.xlsx</c>, побудовані фоновою задачею.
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
    /// Хто замовив експорт — S6: файл побудований у ЙОГО межах читання, і
    /// віддається лише йому, а не будь-кому з видимістю документа.
    /// </param>
    /// <param name="content">Вміст книги.</param>
    /// <param name="lifetime">Скільки живе.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="fileBaseName">X-1: основа імені файлу без розширення; <c>null</c> — ім'я за id документа.</param>
    public Task SaveAsync(
        string exportId, long documentId, int ownerUserId, byte[] content, TimeSpan lifetime, CancellationToken ct,
        string? fileBaseName = null);

    /// <summary>Читає книгу; <c>null</c> — її немає або строк вийшов.</summary>
    /// <param name="exportId">Ключ експорту.</param>
    /// <param name="ct">Скасування.</param>
    public Task<ExportedBook?> FindAsync(string exportId, CancellationToken ct);
}

/// <summary>Готова книга разом із документом, з якого вона побудована.</summary>
/// <param name="DocumentId">Документ — потрібен для перевірки гранта при завантаженні (Q-180).</param>
/// <param name="OwnerUserId">Хто замовив — єдиний, кому книга віддається (S6).</param>
/// <param name="Content">Вміст книги.</param>
/// <param name="FileBaseName">X-1: основа імені файлу; <c>null</c> — завдання до X-1.</param>
public sealed record ExportedBook(long DocumentId, int OwnerUserId, byte[] Content, string? FileBaseName = null);
