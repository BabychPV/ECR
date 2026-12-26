using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Застосування ВЕЛИКОГО імпорту з <c>.xlsx</c> у фоні (директива №11, T10
/// #45).
/// </summary>
/// <remarks>
/// ⚠ Той самий шлях запису, що й синхронний — <see cref="IExcelImporter.ApplyAsync"/>,
/// а не окрема копія логіки. Задача лише переносить виклик у чергу; сам запис
/// (і його правила — конфлікти версій, валідація, перерахунок) лишається
/// одним місцем коду, як і в <see cref="ApplyImportHandler"/>.
/// <para>
/// ⛔ F-01 (UX-PASS, четвертий раунд): задача виконується ВІД ІМЕНІ автора
/// (<see cref="ExcelImportTask.Actor"/>). Доти <c>PatchCellsHandler</c> бачив
/// у фоні анонімного користувача — HTTP-запиту немає, — і кожен імпорт понад
/// поріг падав на 10 % з <c>ECR-AUTH-0401</c>, не записавши нічого. Права
/// перевіряються як для автора (його профіль, його гранти, його групи з
/// токена на момент постановки), і журнал змін підписано ним.
/// </para>
/// </remarks>
public sealed class ExcelImportJob(
    IExcelImporter importer,
    JobActorScope actorScope,
    IAccessDecisionService access,
    ICurrentUser currentUser) : IExcelImportJob
{
    /// <summary>Код задачі в черзі.</summary>
    public static string Code => "excel-import-apply";

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var task = ImportPayload.Parse(payload);

        // ⚠ Завдання без автора (поставлене до F-01) лишається без нього — і
        // відмовляє тією самою `ECR-AUTH-0401`, що й раніше, а не пише від
        // імені системи: «хтось колись поставив» — не автор.
        using var actor = task.Actor is { } author ? actorScope.Enter(author) : null;

        // ⛔ Право — ще раз, у мить виконання, а не лише при постановці: між
        // ними право могли відкликати, і задача не має писати від імені
        // людини, яка вже не має права імпортувати.
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, ApplyImportHandler.Permission, ct)
            .ConfigureAwait(false);

        // ⛔ ФВ-6.14: право — у проєкті документа, як і при постановці.
        await DocumentVisibility
            .RequireVisibleAsync(access, profile, task.DocumentId, ApplyImportHandler.Permission, ct)
            .ConfigureAwait(false);

        await progress.ReportKeyAsync(10, "jobs.importApplyingDiff", ct).ConfigureAwait(false);

        PatchCellsResponse result;
        IReadOnlyList<ImportSplitCell> left;
        try
        {
            // Before the apply: it spends the preview, and nothing else knows which cells of the workbook stay out.
            left = await importer
                .SplitCellsLeftAsync(task.DocumentId, task.PreviewToken, task.OverwriteRows, ct).ConfigureAwait(false);
            result = await importer
                .ApplyAsync(task.DocumentId, task.PreviewToken, task.OverwriteRows, ct).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException busy) when (Passes(busy))
        {
            // ⛔ R7-Y2-02 (X6-02): a sheet of the workbook is being submitted, or its data are busy. The import does not queue behind it with
            // other sheets in hand. The transaction is rolled back, nothing is written, the preview is kept (it is removed only after the
            // commit), so this is neither a failure nor a retry: the task goes back to the queue without counting an attempt. It ends as
            // failed when it has been put off for longer than `JobDeferral.MaxDeferral` (30 minutes by default), and says so. The preview
            // lives 30 minutes from the upload: without a new term the job would end with "the preview has expired" before that.
            await importer.KeepPreviewAsync(task.PreviewToken, ct).ConfigureAwait(false);
            throw new JobDeferredException(RecalculationDocumentLock.DeferDelay, busy.Message);
        }

        // ⚠ Клієнт не забирає окремий файл (на відміну від експорту) — сам
        // результат застосування невеликий, і повідомлення прогресу досить,
        // щоб показати підсумок без другого запиту.
        var counts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cells"] = result.AppliedCells.ToString(CultureInfo.InvariantCulture),
            ["validationCount"] = result.Validation.Count.ToString(CultureInfo.InvariantCulture),
        };
        if (left.Count == 0)
        {
            await progress.ReportKeyAsync(100, "jobs.importApplied", counts, ct).ConfigureAwait(false);
            return;
        }

        // The list in the browser is gone after a reload: the task itself says that the workbook did not go in whole. As many cells
        // are named as the message can hold.
        counts["left"] = left.Count.ToString(CultureInfo.InvariantCulture);
        counts[FirstLeft] = string.Join(
            ", ", left.Take(JobProgressMessageCodec.MaxEncodedLength).Select(c => PlaceOf(c, currentUser.Language)));
        await progress
            .ReportAsync(
                100,
                JobProgressMessageCodec.EncodeWithinLimit(new JobProgressMessageEnvelope("jobs.importAppliedPartly", counts), FirstLeft),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Parameter of the partial result: the first cells that were not written.</summary>
    private const string FirstLeft = "first";

    private static string PlaceOf(ImportSplitCell cell, string? language)
        => $"{(cell.SheetNameL10n ?? cell.TableNameL10n)?.Get(language ?? "en") ?? cell.TableCode} {cell.ExcelCell ?? cell.ColumnCode}";

    /// <summary>Ключ каталогу відмови «аркуш подається» (<c>ECR-DOC-4091</c>).</summary>
    private const string SheetBeingSubmittedKey = "err.ECR-DOC-4091.sheetBeingSubmitted";

    /// <summary>Key of the refusal "the data are busy, nothing was saved".</summary>
    private const string DataBusyKey = "err.ECR-DOC-4091.lockTimeout";

    /// <summary>A refusal that passes by itself, told by code and key, not by text (as in <c>FormulaRecalculationJob</c>).</summary>
    private static bool Passes(ConcurrencyConflictException ex)
        => ex.ErrorCode == Domain.Errors.ErrorCodes.SheetBusy
           && ex.Details?.GetValueOrDefault("messageKey") is SheetBeingSubmittedKey or DataBusyKey;
}

/// <summary>Розбір завдання застосування імпорту.</summary>
internal static class ImportPayload
{
    private static readonly System.Text.Json.JsonSerializerOptions Options =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Розбирає завдання черги.</summary>
    public static ExcelImportTask Parse(object? payload)
    {
        if (payload is ExcelImportTask typed)
        {
            return typed;
        }

        var json = payload as string ?? System.Text.Json.JsonSerializer.Serialize(payload);

        return System.Text.Json.JsonSerializer.Deserialize<ExcelImportTask>(json, Options)
               ?? throw new InvalidOperationException(
                   "Import apply job cannot be parsed: unknown payload shape.");
    }
}
