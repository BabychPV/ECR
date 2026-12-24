using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Побудова книги <c>.xlsx</c> у фоні.
/// </summary>
/// <remarks>
/// Бюджет експорту — 10 с p95 (tz/08 §8.2), і це середнє: книга на 500×60×12
/// будується довше за будь-який розумний HTTP-таймаут.
///
/// ⚠ <b>Готовий файл кладеться у сховище експорту</b>, а не віддається у
/// відповідь: операція фонова, і відповіді на неї вже ніхто не чекає.
/// Забирає книгу окремий запит — <c>GET /api/v1/documents/{id}/export/{exportId}</c>
/// (`P-14`).
/// <para>
/// Тримати файл у памʼяті задачі або писати в тимчасову теку інстансу було б
/// гірше: у першому випадку він зникає разом із задачею, у другому — його не
/// бачить інстанс, на який потрапить наступний запит.
/// </para>
/// </remarks>
public sealed class ExcelExportJob(
    IExcelExporter exporter,
    DocumentDataExporter data,
    IExportStore exports,
    IAccessDecisionService access,
    Ecr.Application.Documents.CalculationYear.CalculationYearViewBuilder? calculationYear = null,
    IRegistryWorkbookWriter? sheetWriter = null,
    ICalculationRowStatusStore? rowStatuses = null,
    RowStatusVisibility? rowStatusVisibility = null)
    : IExcelExportJob
{
    /// <summary>Код задачі в черзі.</summary>
    public static string Code => "excel-export";

    /// <summary>
    /// Скільки живе готовий файл.
    /// </summary>
    /// <remarks>
    /// Година — це час, за який людина встигає забрати файл, за яким сама ж
    /// прийшла. Довше тримати немає сенсу: книга — знімок даних на момент
    /// побудови, і за добу вона вже не відповідає документу.
    /// </remarks>
    public static TimeSpan Lifetime => TimeSpan.FromHours(1);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var task = ExportPayload.Parse(payload);

        // ⛔ S6: файл кладеться під замовником, і завантажує його лише він.
        // Завдання без замовника (поставлене до цієї правки) не будує нічого:
        // файл без власника не віддав би ніхто, а будувати його — марна робота.
        var ownerUserId = task.RequestedByUserId
                          ?? throw new Ecr.Application.Errors.AccessDeniedException(
                              "ECR-AUTH-0401",
                              "The export task does not name its requester: rebuild the export.",
                              new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        await progress.ReportKeyAsync(10, "jobs.exportReadingDocument", ct).ConfigureAwait(false);

        byte[] content;
        if (task.CalcResults is { } spec)
        {
            content = await CalculationYearAsync(task, spec, ownerUserId, ct).ConfigureAwait(false);
            await SaveAsync(task, ownerUserId, content, progress, ct).ConfigureAwait(false);
            return;
        }

        var options = await WithReadScopeAsync(task, ownerUserId, ct).ConfigureAwait(false);

        if (task.Format is null or DocumentExportFormat.Xlsx)
        {
            await using var book = await exporter
                .ExportAsync(task.DocumentId, options, ct)
                .ConfigureAwait(false);

            content = await ReadAllBytesAsync(book, ct).ConfigureAwait(false);
        }
        else
        {
            content = await data
                .ExportAsync(
                    task.DocumentId, options.PeriodKey, task.Format, options.IncludeFormulas,
                    options.HiddenTableDefIds, options.HiddenColumnDefIds, ct, options.Language)
                .ConfigureAwait(false);
        }

        await SaveAsync(task, ownerUserId, content, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Книга огляду року: огляд будується для профілю ЗАМОВНИКА тим самим будівником, що й екран, — межі читання
    /// ті самі, що він бачив.
    /// </summary>
    private async Task<byte[]> CalculationYearAsync(
        ExcelExportTask task,
        Ecr.Application.Documents.CalculationYear.CalculationYearExportSpec spec,
        int ownerUserId,
        CancellationToken ct)
    {
        if (calculationYear is null || sheetWriter is null)
        {
            throw new InvalidOperationException("Year overview export is not registered in the container.");
        }

        var profile = await access.BuildProfileAsync(ownerUserId, ct).ConfigureAwait(false);
        var view = await calculationYear.BuildAsync(profile, task.DocumentId, spec.Year, ct).ConfigureAwait(false);

        // ✎ R3 F2 (AC-9): «Calculation status» of every row the runs looked at (inactive rows kept), from what the runs
        // stored — within the same read limits as the view (a hidden table is not exported).
        IReadOnlyList<RowStatusYearLine>? statusLines = null;
        if (rowStatuses is not null)
        {
            statusLines = await rowStatuses.ReadYearAsync(task.DocumentId, spec.Year, ct).ConfigureAwait(false);
            if (DocumentSheetVisibility.HasRestrictions(profile))
            {
                var scope = await access.ReadScopeAsync(profile, task.DocumentId, ct).ConfigureAwait(false);
                var required = rowStatusVisibility is null
                    ? new Dictionary<int, RowStatusColumns>()
                    : await rowStatusVisibility
                        .RequiredColumnsAsync(
                            task.DocumentId,
                            [.. statusLines.Select(l => l.PeriodKey).Distinct()],
                            [.. statusLines.Select(l => (l.TemplateVersionId, l.TableDefId)).Distinct()],
                            ct)
                        .ConfigureAwait(false);
                var scopes = statusLines.Select(l => l.PeriodKey).Distinct()
                    .ToDictionary(p => p, p => scope.InPeriod(new Ecr.Domain.ValueObjects.PeriodKey(p)));
                var statusScopes = rowStatusVisibility is null
                    ? scopes
                    : await rowStatusVisibility.StatusScopesAsync(task.DocumentId, scopes.Keys, scope, ct).ConfigureAwait(false);
                statusLines = RowStatusVisibility.Filter(statusLines, required, p => scopes[p], p => statusScopes[p]);
            }
        }

        var sheets = Ecr.Application.Documents.CalculationYear.CalculationYearWorkbook.Sheets(view, spec, task.Options.Language, statusLines);

        await using var book = await sheetWriter.WriteAsync(sheets, ct).ConfigureAwait(false);
        return await ReadAllBytesAsync(book, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Читає книгу в ОДИН масив. ⚠ PSS-16: раніше потік → <c>MemoryStream</c> (росте подвоєнням) → <c>ToArray()</c> —
    /// у пам'яті одночасно до трьох копій книги, а в API-процесі експортів буває два. Книга від рушія — тимчасовий
    /// файл із відомою довжиною, тож масив виділяється точно й заповнюється напряму: одна копія.
    /// </summary>
    internal static async Task<byte[]> ReadAllBytesAsync(Stream book, CancellationToken ct)
    {
        if (book.CanSeek)
        {
            var remaining = book.Length - book.Position;
            if (remaining > Array.MaxLength)
            {
                throw new InvalidOperationException("The export workbook is too large for a single buffer.");
            }

            var exact = new byte[(int)remaining];
            await book.ReadExactlyAsync(exact, ct).ConfigureAwait(false);
            return exact;
        }

        using var buffer = new MemoryStream();
        await book.CopyToAsync(buffer, ct).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private async Task SaveAsync(
        ExcelExportTask task, int ownerUserId, byte[] content, IJobProgress progress, CancellationToken ct)
    {
        await progress.ReportKeyAsync(80, "jobs.exportSavingWorkbook", ct).ConfigureAwait(false);

        await exports
            .SaveAsync(task.ExportId, task.DocumentId, ownerUserId, content, Lifetime, ct, task.FileBaseName)
            .ConfigureAwait(false);

        // ⚠ Q-326: НЕ конвертується на структурований ключ. Ключ
        // повідомляється в прогресі: саме за ним клієнт (`ExportButton.tsx`),
        // побачивши завершення задачі, забирає книгу — `exportId` тут ДАНІ,
        // а не текст для людини, і `JobProgressMessageResolver` пропускає
        // будь-який рядок, що не є JSON-конвертом, без змін.
        await progress.ReportAsync(100, task.ExportId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Режим експорту з межами читання: ті, що приїхали в завданні, або — коли
    /// їх немає — пораховані тут від імені замовника.
    /// </summary>
    /// <remarks>
    /// ⛔ S6, закрито за замовчуванням. <c>null</c> у межах — це завдання, що
    /// не несе їх (поставлене до S6 або викликачем, який їх не порахував), а
    /// не «заборон немає». Раніше такий експорт ішов без фільтра, тобто
    /// віддавав заборонені таблиці й колонки. Тепер межі рахуються на момент
    /// виконання тим самим <see cref="IAccessDecisionService.ReadScopeAsync"/>,
    /// що й у <c>ExportDocumentHandler</c>, для профілю замовника.
    /// Порожній список (заборон справді немає) — не <c>null</c> і не
    /// перераховується.
    /// </remarks>
    private async Task<ExcelExportOptions> WithReadScopeAsync(ExcelExportTask task, int ownerUserId, CancellationToken ct)
    {
        if (task.Options.HiddenTableDefIds is not null && task.Options.HiddenColumnDefIds is not null)
        {
            return task.Options;
        }

        var profile = await access.BuildProfileAsync(ownerUserId, ct).ConfigureAwait(false);
        var readable = await access.ReadScopeAsync(profile, task.DocumentId, ct).ConfigureAwait(false);

        return task.Options with
        {
            HiddenTableDefIds = readable.HiddenTableIds(),
            HiddenColumnDefIds = readable.HiddenColumnIds(),
        };
    }
}

/// <summary>Розбір завдання експорту.</summary>
internal static class ExportPayload
{
    private static readonly System.Text.Json.JsonSerializerOptions Options =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Розбирає завдання черги.</summary>
    public static ExcelExportTask Parse(object? payload)
    {
        if (payload is ExcelExportTask typed)
        {
            return typed;
        }

        var json = payload as string ?? System.Text.Json.JsonSerializer.Serialize(payload);

        return System.Text.Json.JsonSerializer.Deserialize<ExcelExportTask>(json, Options)
               ?? throw new InvalidOperationException(
                   "Export job cannot be parsed: unknown payload shape.");
    }
}
