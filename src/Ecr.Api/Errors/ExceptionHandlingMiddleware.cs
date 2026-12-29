using System.Text.Json;
using Ecr.Api.Middleware;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Errors;

/// <summary>
/// Turns exceptions into <see cref="EcrProblemDetails"/>.
/// </summary>
/// <remarks>
/// The client must distinguish causes **by code**, not parse text: that is why
/// the code is stable, while the message is localized and may change.
/// </remarks>
public sealed partial class ExceptionHandlingMiddleware(
    RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
{
    private const string ProblemJson = "application/problem+json";

    /// <summary>Налаштування серіалізації, спільні на весь застосунок.</summary>
    /// <remarks>
    /// <see cref="JsonSerializerOptions"/> caches type metadata inside
    /// itself. Creating it for every error means rebuilding this cache
    /// every time — and errors happen exactly when the system is under load.
    /// </remarks>
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled exception. CorrelationId={CorrelationId}")]
    private partial void LogUnhandled(Exception exception, string correlationId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Database temporarily busy or unavailable (503, Retry-After); {Code}. CorrelationId={CorrelationId}")]
    private partial void LogDatabaseBusy(Exception exception, string code, string correlationId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The database refused to change a published template version; no check before it did. {Code}. CorrelationId={CorrelationId}")]
    private partial void LogFrozenByDatabase(Exception exception, string code, string correlationId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Request rejected: {Code} ({Status}). CorrelationId={CorrelationId}")]
    private partial void LogRejected(string code, int status, string correlationId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Response already started, ProblemDetails not sent; connection aborted. CorrelationId={CorrelationId}")]
    private partial void LogTooLate(string correlationId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Client dropped the connection mid-request; the exception after the abort is not a server failure. CorrelationId={CorrelationId}")]
    private partial void LogClientGone(Exception exception, string correlationId);

    /// <summary>Handles the request.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (Exception ex) when (context.RequestAborted.IsCancellationRequested && ex is not AccessDeniedException)
        {
            // The client dropped off. Nobody will read the response body, and a new error
            // code must not be created for this: every catalog code
            // is checked against `02-contracts.md` §7 in both directions, and a code that
            // nobody would see would stay there forever as a dead row.
            //
            // ⛔ R5-E1/E1-03: the filter is on an ABORTED REQUEST, not on the exception type. On cancellation SqlClient
            // throws a `SqlException` "Operation cancelled by user", not an OCE (as `JobWorker` and
            // `SqlDistributedLock` also acknowledge) — and a client abort in the middle of SQL went to a 500 with Error.
            // A non-OCE leaves a trace (Information with a stack), but not as an "unhandled error".
            // An access denial goes the usual way: the trace in the security journal (FR-5.24) does not depend on the client.
            if (ex is not OperationCanceledException)
            {
                var correlationId = CorrelationIdOf(context);
                LogClientGone(ex, correlationId);
            }

            // ⛔ After the response has started, the `StatusCode` setter in Kestrel throws `InvalidOperationException`.
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            }
        }
        catch (Exception ex)
        {
            await WriteAsync(context, ex).ConfigureAwait(false);
        }
    }

    private static string CorrelationIdOf(HttpContext context)
        => context.Items.TryGetValue(CorrelationIdMiddleware.ItemKey, out var raw)
            ? raw as string ?? string.Empty
            : string.Empty;

    private async Task WriteAsync(HttpContext context, Exception exception)
    {
        var correlationId = CorrelationIdOf(context);

        var (status, code, message, details) = Map(exception);

        // FR-12.7: ecr.conflict.count — once per request (the final exception has already arrived here).
        if (exception is ConcurrencyConflictException)
        {
            context.RequestServices.GetService<Observability.EcrMetrics>()?.RecordConflict();
        }

        if (status == StatusCodes.Status503ServiceUnavailable && IsTransientDatabaseFailure(exception))
        {
            // ⛔ RC19 P3-2: temporary DB busyness (command timeout -2, 1205 after retries, connection drop) —
            // this is a "try in a moment" that the client already received as 503 + Retry-After, not an unhandled exception: the
            // Error level served as a false signal of a code defect. The stack stays (Warning) — the cause is looked for in it.
            LogDatabaseBusy(exception, code, correlationId);
            context.RequestServices?.GetService<Observability.EcrMetrics>()?.RecordDatabaseBusy(DatabaseBusyKind(exception));
        }
        else if (status >= StatusCodes.Status500InternalServerError)
        {
            // The stack goes TO THE LOG, and only there. The client gets a CorrelationId —
            // that is enough to find this very entry.
            LogUnhandled(exception, correlationId);
        }
        else if (Ecr.Infrastructure.Persistence.FrozenStructureRefusal.Is(exception))
        {
            LogFrozenByDatabase(exception, code, correlationId);
        }
        else
        {
            LogRejected(code, status, correlationId);
        }

        // FR-5.24: an access denial leaves a trace in the security journal. ⛔ After the response
        // nothing depends on the write: a journal failure is a log matter, not a different status.
        if (status == StatusCodes.Status403Forbidden && exception is AccessDeniedException denied)
        {
            await RecordDenialAsync(context, denied, correlationId).ConfigureAwait(false);
        }

        if (context.Response.HasStarted)
        {
            // The response has already gone — it cannot be rewritten. Silently
            // swallowing this is worse than leaving a trace in the journal.
            //
            // ⛔ R5-E1/E1-02: and completing the pipeline normally is NOT allowed either: Kestrel then honestly closes
            // the chunked body, and a streamed CSV (`AuditController.ExportStructure`) arrives TRUNCATED
            // but with status 200 — the client takes an incomplete export for a whole one. `Abort` tears the connection
            // (RST/no final chunk), and the client sees a transfer failure, not "success".
            LogTooLate(correlationId);
            context.Abort();
            return;
        }

        details = await WithReadableNamesAsync(context, status, details).ConfigureAwait(false);

        // ⛔ X5-02: the catalog is read ONCE per response (previously twice: title and detail,
        // each a new connection and `SELECT Revision`). And for a temporary DB failure — not at all:
        // the catalog lives in the same DB, and going to it on a 503 `databaseBusy` waited for `Connect Timeout`
        // twice (up to ~30 s), took connections from an already exhausted pool and still returned the code instead of
        // the title and a Ukrainian sentence. Then the code and `messageKey` go without a detail, and the text
        // in the user's language is taken by the client from its own catalog (`problemText`).
        var strings = new CatalogOnce(
            context, skip: status == StatusCodes.Status503ServiceUnavailable && IsTransientDatabaseFailure(exception));

        // fx-names-in-refusals: the names of sheets, tables and columns in the language of the person, once for the text and the extensions.
        if (details is not null && details.Values.Any(v => v is Ecr.Domain.ValueObjects.LocalizedText))
        {
            details = MessageNames.InLanguage(details, (await strings.GetAsync().ConfigureAwait(false))?.LanguageCode);
        }

        var problem = new EcrProblemDetails
        {
            Status = status,
            Title = await LocalizedTitleAsync(strings, code, details).ConfigureAwait(false),
            Detail = await LocalizedDetailAsync(strings, code, message, details).ConfigureAwait(false),
            Type = $"https://ecr.example.com/errors/{code}",
            Instance = context.Request.Path,
            ErrorCode = code,
            CorrelationId = correlationId,
            Extensions2 = details,
        };

        // Extensions are duplicated into the standard ProblemDetails dictionary: that is
        // what the client sees in the JSON, the separate Extensions2 field is needed only
        // for typed access from code.
        problem.Extensions["errorCode"] = code;
        problem.Extensions["correlationId"] = correlationId;
        if (details is not null)
        {
            foreach (var (key, value) in details)
            {
                // ⛔ B-06 (UX pass, fourth round): the reserved name
                // `problem+json` is NOT copied from the details. Extensions
                // are serialized next to the standard members, so
                // `["detail"] = …` gave TWO `detail` keys in one object —
                // and the client's `JSON.parse` took the LAST one: the raw Ukrainian sentence
                // of the handler (or `null`) instead of the already localized one. Likewise
                // `errorCode`/`correlationId` from the details would quietly overwrite the
                // real ones.
                if (ReservedMembers.Contains(key))
                {
                    continue;
                }

                problem.Extensions[key] = value;
            }
        }

        // ⛔ `Response.Clear()` erases ALL headers, including `Set-Cookie`,
        // which a handler HIGHER in the pipeline may have left before throwing
        // the exception (for example, `SecurityStampMiddleware.SignOutAsync` for
        // a revoked role). Without preserving this header the client would carry
        // a dead cookie until its expiry — and get 401 on EVERY request,
        // including public ones (`GET /ui-strings`) and even on `/logout` itself,
        // with no way out of this state other than manually erasing the
        // cookie in the browser.
        var setCookie = context.Response.Headers.SetCookie;

        context.Response.Clear();
        context.Response.StatusCode = status;
        context.Response.ContentType = ProblemJson;
        if (setCookie.Count > 0)
        {
            context.Response.Headers.SetCookie = setCookie;
        }

        // ⛔ R5-E1/E1-04: the 503 of a temporary DB failure tells the client when to retry.
        if (status == StatusCodes.Status503ServiceUnavailable && IsTransientDatabaseFailure(exception))
        {
            context.Response.Headers.RetryAfter =
                DatabaseBusyRetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            problem,
            SerializerOptions,
            context.RequestAborted).ConfigureAwait(false);
    }

    private const string ProjectIdDetail = "projectId";

    private const string DocumentIdDetail = "documentId";

    /// <summary>One uniform answer for whatever was asked in a document and is not there; the document keeps the number it was asked by.</summary>
    private const string DocumentNotFoundKey = "err.ECR-DOC-0404.document";

    /// <summary>The numbers a refusal can have a name for, with the detail that holds it.</summary>
    private static readonly Dictionary<string, string> Named = new(StringComparer.Ordinal)
    {
        [ProjectIdDetail] = MessageNames.ProjectName,
        [DocumentIdDetail] = MessageNames.DocumentKey,
    };

    /// <summary>
    /// A refusal that names a project or a document by its number gets the name beside it, and a period what it is in that project, when the
    /// person may see the thing: a read by the key for each, only here. For anybody else the number stays, so the answer about a hidden thing
    /// and about a missing one is the same. "Document not found" keeps the number for everybody: it also answers for a part of a document.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, object?>?> WithReadableNamesAsync(
        HttpContext context, int status, IReadOnlyDictionary<string, object?>? details)
    {
        if (status >= StatusCodes.Status500InternalServerError || details is null || !details.TryGetValue(MessageKeyDetailName, out var key)
            || key is DocumentNotFoundKey)
        {
            return details;
        }

        var parameters = UiStringResolver.Parameters(details);
        var numbers = parameters
            .Where(p => Named.TryGetValue(p.Key, out var name) && !details.ContainsKey(name))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

        // Whatever the sentence calls it (period, periods, month): a key of a period needs the kind of the periods.
        if (!details.ContainsKey(UiStringResolver.PeriodKindDetail) && UiStringResolver.PeriodKeyIn(parameters) is { } periodKey)
        {
            numbers[UiStringResolver.PeriodKeyParameter] = periodKey;
        }

        if (!numbers.ContainsKey(ProjectIdDetail) && !numbers.ContainsKey(DocumentIdDetail))
        {
            return details;
        }

        try
        {
            var names = context.RequestServices?.GetService<ReadableNames>();
            var user = context.RequestServices?.GetService<ICurrentUser>();
            if (names is null || user?.UserId is not { } userId)
            {
                return details;
            }

            var found = await names.OfAsync(userId, numbers, user.Language, context.RequestAborted).ConfigureAwait(false);
            if (found.Count == 0)
            {
                return details;
            }

            var result = new Dictionary<string, object?>(details, StringComparer.Ordinal);
            foreach (var (name, text) in found)
            {
                result[name] = text;
            }

            return result;
        }
#pragma warning disable CA1031 // The reason is the same as in LocalizedTitleAsync: the error handler does not fail a second time.
        catch (Exception)
#pragma warning restore CA1031
        {
            return details;
        }
    }

    /// <summary>Передає відмову журналу безпеки; нічого не кидає (ФВ-5.24).</summary>
    /// <remarks>
    /// ⚠ The service is taken from <c>RequestServices</c>, not from the constructor: tests
    /// create this middleware directly with two arguments, and without registration
    /// (<c>GetService</c> → <c>null</c>) the denial is simply not journaled.
    /// The service itself does not throw either — the second <c>catch</c> only insures against a substituted one.
    /// </remarks>
    private async Task RecordDenialAsync(HttpContext context, AccessDeniedException denied, string correlationId)
    {
        try
        {
            var auditor = context.RequestServices?.GetService<Ecr.Api.Security.IAccessDenialAuditor>();
            if (auditor is not null)
            {
                // `None`, not `RequestAborted`: a client that left does not cancel the fact of the denial.
                // The write time is bounded by the service itself.
                await auditor.RecordAsync(context, denied, CancellationToken.None).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The reason is in <remarks>: the denial journal does not change the response.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogDenialAuditFailed(ex, correlationId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Access-denial journal threw; response left unchanged. CorrelationId={CorrelationId}")]
    private partial void LogDenialAuditFailed(Exception exception, string correlationId);

    /// <summary>
    /// Заголовок відповіді: текст із каталогу за ключем <c>err.&lt;код&gt;</c>,
    /// інакше сам код (ФВ-14.9a, <c>D-111</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Механізм локалізації один, не два. ФВ-14.9a каже прямо: повідомлення
    /// каталогу помилок — це записи того самого <c>sys.UiString</c> із
    /// префіксом <c>err.</c>, і <b>резолвить їх сервер</b>. Обидві половини
    /// механізму вже існували — п'ять ключів <c>err.ECR-…</c> у seed і
    /// <c>UiStringResolver.ResolveError</c>, — і не була написана рівно одна
    /// сполучна ланка: ця. Тому ключі не читав НІХТО, а заголовком помилки
    /// їхав сам код: користувач бачив «ECR-AUTH-0423» замість «обліковий запис
    /// заблоковано», причому будь-якою мовою однаково.
    ///
    /// ⚠ <c>Title</c> is replaced, not <c>Detail</c>. <c>Detail</c> carries the server
    /// specifics ("Project 42 not found") — which <c>07-checkpoints</c> Stage 6
    /// forbids losing ("something went wrong" is forbidden).
    /// The catalog gives a constant text per code, and together they read as a title
    /// plus a detail.
    ///
    /// ⚠ Ключа немає — повертається сам код, а не рядок «err.ECR-…»:
    /// <c>ResolveError</c> підставляє ключ, і показати його користувачеві було
    /// б гірше за код, який принаймні названий у контракті.
    ///
    /// ⛔ Any catalog failure is swallowed. This is an ERROR handler: if the database
    /// is unavailable (and 500s occur en masse exactly then), going for a translation
    /// would throw a second time — already outside the pipeline's <c>try</c>, and the client would receive
    /// a dropped connection instead of <c>problem+json</c>.
    /// </remarks>
    private static async Task<string> LocalizedTitleAsync(
        CatalogOnce catalog, string code, IReadOnlyDictionary<string, object?>? details = null)
    {
        try
        {
            var strings = await catalog.GetAsync().ConfigureAwait(false);

            if (strings is null)
            {
                return code;
            }

            // ⛔ T3-07: one code (`ECR-TMPL-0409`) covers different states ("version published", "link
            // code taken"), and the shared per-code title lied for the second. A throw may carry
            // its own title: the key `<messageKey>.title` (optional) takes precedence over `err.<code>`.
            if (details is not null
                && details.TryGetValue(MessageKeyDetailName, out var keyValue)
                && keyValue is string messageKey)
            {
                var specific = UiStringResolver.Resolve(strings, messageKey + ".title");

                if (!string.Equals(specific, messageKey + ".title", StringComparison.Ordinal))
                {
                    return specific;
                }
            }

            var text = UiStringResolver.ResolveError(strings, code);

            return string.Equals(text, UiStringResolver.ErrorKeyPrefix + code, StringComparison.Ordinal)
                ? code
                : text;
        }
#pragma warning disable CA1031 // The reason is in ⛔ above: an error in the error handler must not reach the client.
        catch (Exception)
#pragma warning restore CA1031
        {
            return code;
        }
    }

    /// <summary>Strings catalog in the request language — read at most ONCE per response (X5-02).</summary>
    /// <remarks>
    /// <c>null</c> — каталогу немає: служби не зареєстровано (тести конвеєра), читання впало
    /// або читати не можна взагалі (<c>skip</c>: тимчасовий збій БД). Два останні випадки —
    /// <see cref="Unavailable"/>: подробицю з ключем тоді локалізує клієнт.
    /// </remarks>
    private sealed class CatalogOnce(HttpContext context, bool skip)
    {
        private Task<UiStringCatalog?>? _load;

        /// <summary>The catalog should have existed but was not read (DB or read failure).</summary>
        public bool Unavailable { get; private set; } = skip;

        /// <summary>The catalog or <c>null</c>; does not throw.</summary>
        internal Task<UiStringCatalog?> GetAsync() => _load ??= LoadAsync();

        private async Task<UiStringCatalog?> LoadAsync()
        {
            if (Unavailable)
            {
                return null;
            }

            try
            {
                var catalog = context.RequestServices?.GetService<IUiStringCatalog>();
                var currentUser = context.RequestServices?.GetService<ICurrentUser>();

                if (catalog is null || currentUser is null)
                {
                    return null;
                }

                return await catalog.GetAsync(currentUser.Language, context.RequestAborted).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The reason is in ⛔ LocalizedTitleAsync: an error in the error handler must not reach the client.
            catch (Exception)
#pragma warning restore CA1031
            {
                Unavailable = true;
                return null;
            }
        }
    }

    /// <summary>Catalog key for the "Permission required" label before the permission code.</summary>
    private const string RequiresPermissionKey = "err.ECR-AUTH-0403.requiresPermission";

    /// <summary>Key in <c>Details</c> marking the generalized localization path (below).</summary>
    private const string MessageKeyDetailName = "messageKey";

    /// <summary>
    /// Клієнтська <c>Detail</c>: здебільшого — те саме `message`, яке вже
    /// написане людською мовою прямо в обробнику. Виняток — винятки, що
    /// несуть СТРУКТУРОВАНУ подробицю замість готового речення — для них
    /// речення будується тут із каталогу, тим самим механізмом, що й
    /// <see cref="LocalizedTitleAsync"/> для заголовка. Два незалежних шляхи:
    /// (1) узагальнений — БУДЬ-ЯКИЙ виняток із <c>Details["messageKey"]</c>
    /// (`Q-30x`: домени, що не мають доступу до каталогу — насамперед
    /// `Ecr.Domain`, напр. <c>EcrCode.Create</c> — несуть ключ і сирі
    /// підстановки, а не готове речення); (2) `ECR-AUTH-0403` — старший,
    /// точковий шлях (`Q-242`/`Q-300`), лишений без змін, щоб не чіпати вже
    /// доведений код.
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього подробиця доїжджала клієнту сирим українським реченням
    /// незалежно від мови інтерфейсу користувача — текст, написаний
    /// розробником обробника для СЕРВЕРНОГО боку, а не для показу (виявлено
    /// реальним входом у застосунок під час аудиту, не прогоном тестів:
    /// `Title` уже читався каталогом за `D-95`, а `Detail` поруч — ні, і
    /// речення виходило двомовним).
    /// </remarks>
    private static async Task<string?> LocalizedDetailAsync(
        CatalogOnce catalog, string code, string message, IReadOnlyDictionary<string, object?>? details)
    {
        if (details is not null
            && details.TryGetValue(MessageKeyDetailName, out var keyValue)
            && keyValue is string messageKey)
        {
            return await ResolveGenericMessageAsync(catalog, message, messageKey, details).ConfigureAwait(false);
        }

        if (!string.Equals(code, ErrorCodes.Forbidden, StringComparison.Ordinal)
            || details is null
            || !details.TryGetValue("permission", out var permissionValue)
            || permissionValue is not string permission)
        {
            return message;
        }

        try
        {
            var strings = await catalog.GetAsync().ConfigureAwait(false);

            if (strings is null)
            {
                return message;
            }

            var label = UiStringResolver.Resolve(strings, RequiresPermissionKey);

            // No key in the catalog — a raw (Ukrainian) sentence is better than
            // the key itself concatenated with the permission code.
            return string.Equals(label, RequiresPermissionKey, StringComparison.Ordinal)
                ? message
                : $"{label} {UiStringResolver.PermissionName(strings, permission) ?? permission}";
        }
#pragma warning disable CA1031 // The reason is the same as in LocalizedTitleAsync: the error handler does not fail a second time.
        catch (Exception)
#pragma warning restore CA1031
        {
            return message;
        }
    }

    /// <summary>
    /// Узагальнений шлях (`Q-30x`): резолвить <paramref name="messageKey"/> із
    /// каталогу й підставляє в нього решту <paramref name="details"/> як
    /// <c>{ім'я}</c>-плейсхолдери (<see cref="UiStringResolver.Format"/>, той
    /// самий синтаксис, що й клієнтський <c>t()</c>). Дозволяє БУДЬ-ЯКОМУ
    /// винятку — насамперед <c>DomainException</c> із <c>Ecr.Domain</c>, де
    /// каталогу взагалі нема, — дійти до клієнта локалізованим без власного
    /// точкового арму в цьому файлі на кожен новий код.
    /// </summary>
    /// <remarks>
    /// ⛔ X5-02: каталог недоступний (збій читання або тимчасовий збій БД) — подробиці НЕМАЄ
    /// (<c>null</c>), а не українського речення розробника: <c>messageKey</c> у відповіді каже
    /// клієнтові, що подробиця «каталожна», і він показав би її як є. Без подробиці клієнт бере
    /// текст за тим самим ключем зі свого каталогу (<c>problemText</c>).
    /// </remarks>
    private static async Task<string?> ResolveGenericMessageAsync(
        CatalogOnce catalog, string message, string messageKey, IReadOnlyDictionary<string, object?> details)
    {
        try
        {
            var strings = await catalog.GetAsync().ConfigureAwait(false);

            if (strings is null)
            {
                return catalog.Unavailable ? null : message;
            }

            var template = UiStringResolver.Resolve(strings, messageKey);

            // No key in the catalog — a raw (developer-written)
            // sentence is better than the key itself shown to the user as text.
            if (string.Equals(template, messageKey, StringComparison.Ordinal))
            {
                return message;
            }

            // ⛔ Not only `string`: a number in the details (`["maxLength"] = 64`) would otherwise leave
            // the user with `{maxLength}` in curly braces (class `D1`).
            return UiStringResolver.Format(
                template,
                // ✎ integ-row-label-messages: the row's service key (GUID) does not get into the text.
                RowKeyText.Humanize(
                    UiStringResolver.WithLocalizedPeriods(
                        strings,
                        UiStringResolver.WithLocalizedStates(
                            strings,
                            messageKey,
                            UiStringResolver.WithLocalizedWhat(
                                strings,
                                UiStringResolver.WithLocalizedReason(
                                    strings,
                                    UiStringResolver.WithLocalizedPermission(
                                        strings, MessageNames.ForSentence(UiStringResolver.Parameters(details))))))),
                    strings.LanguageCode,
                    strings));
        }
#pragma warning disable CA1031 // The reason is the same as in LocalizedTitleAsync: the error handler does not fail a second time.
        catch (Exception)
#pragma warning restore CA1031
        {
            return message;
        }
    }

    /// <summary>Exception → response code, error code, message, details.</summary>
    /// <remarks>
    /// ⚠ For 500 the message is **constant and meaningless** on purpose: the text
    /// of an exception may contain DB object names, query fragments, and in
    /// the worst case — parameter values. This is a surface for reconnaissance, and
    /// the client does not need it (FR-6.11).
    /// </remarks>
    internal static (int Status, string Code, string Message, IReadOnlyDictionary<string, object?>? Details) Map(
        Exception exception) => exception switch
    {
        // ⛔ `e.Details`, not `null`. There used to be a hard `null` here — and
        // even if the 404 carried a `messageKey`, it would not have reached
        // `LocalizedDetailAsync`: the detail was dropped exactly here, one line earlier than
        // the only place that reads it (`Q-341`).
        NotFoundException e =>
            (StatusCodes.Status404NotFound, e.ErrorCode, e.Message, e.Details),

        // 401 and 403 are distinguished by CODE, not by exception type: "not logged in" and "logged in
        // but has no permission" are different responses, and the client must tell them apart,
        // because for the first it shows a login form, and for the second a message.
        AccessDeniedException e when e.ErrorCode == ErrorCodes.Unauthorized =>
            (StatusCodes.Status401Unauthorized, e.ErrorCode, e.Message, e.Details),

        AccessDeniedException e =>
            (StatusCodes.Status403Forbidden, e.ErrorCode, e.Message, e.Details),

        // ⛔ FR-16.5: a conversion between different dimensions (a contextual coefficient such as
        // density) is rejected by CHECK `CK_Conv_SameDimension`, and without this arm
        // `DbUpdateException` went to the fallback as a bare 500. The data contradicts the rule — 422.
        Microsoft.EntityFrameworkCore.DbUpdateException e
            when e.GetBaseException().Message.Contains("CK_Conv_SameDimension", StringComparison.Ordinal) =>
            (StatusCodes.Status422UnprocessableEntity, ErrorCodes.UnitContextualCoefficient,
             "Контекстний коефіцієнт не може бути конверсією між різними розмірностями.",
             new Dictionary<string, object?>
             {
                 ["messageKey"] = "err.ECR-UOM-4221.differentDimension",
             }),

        // ⛔ Audit L7-08 (FR-13.3): two parallel publications of two methodology drafts for the same date
        // both pass the in-memory check, and the second is rejected only by the index `UQ_MV_Effective`.
        // Without the arm this is a `DbUpdateException` in the fallback — a bare 500 on an ordinary race. It is a state
        // conflict (409), the same code as in the aggregate check (`Methodology.PublishVersion`).
        // ⚠ The catalog key is DIFFERENT: SQL Server does not name the competing version (only the key value:
        // methodology, date), while `effectiveDateTaken` requires `{version}` — so its own
        // `effectiveDateTakenNoVersion` without it; the date is taken from the violation text.
        Microsoft.EntityFrameworkCore.DbUpdateException e
            when e.GetBaseException().Message.Contains("UQ_MV_Effective", StringComparison.Ordinal) =>
            (StatusCodes.Status409Conflict, "ECR-CALC-0409",
             "Інша версія цієї методології уже чинна від тієї самої дати: дві опубліковані версії від "
             + "однієї дати роблять вибір методології неоднозначним (ФВ-13.3).",
             new Dictionary<string, object?>
             {
                 ["messageKey"] = "err.ECR-CALC-0409.effectiveDateTakenNoVersion",
                 ["effectiveFrom"] = System.Text.RegularExpressions.Regex
                     .Match(e.GetBaseException().Message, @"\d{4}-\d{2}-\d{2}").Value,
             }),

        // ⛔ N2-05 (AN-72): two simultaneous FIRST `PUT …/category-rule` of one version both read "no rule"
        // and both add a row; the second is rejected only by `UQ_CategoryRule_Version`. Without the arm this is a
        // `DbUpdateException` in the fallback — a bare 500 on an ordinary race. A state conflict: 409, key without
        // substitutions (a repeated PUT will already overwrite the rule that appeared).
        Microsoft.EntityFrameworkCore.DbUpdateException e
            when e.GetBaseException().Message.Contains("UQ_CategoryRule_Version", StringComparison.Ordinal) =>
            (StatusCodes.Status409Conflict, "ECR-CALC-0409",
             "Правило категорії цієї версії щойно створив хтось інший: перечитайте версію й збережіть правило ще раз.",
             new Dictionary<string, object?>
             {
                 ["messageKey"] = "err.ECR-CALC-0409.categoryRuleConcurrent",
             }),

        // ⛔ P1 (human 08.11, correlation e16184de): re-assigning a role whose row already exists
        // (a row substitution surfaced) gave `UQ_RoleAssignment_User` in the fallback — a bare 500
        // "Internal error". `UserStore.ReplaceRolesAsync` now updates the existing row; the arm stays
        // for the race of two simultaneous saves: a state conflict, 409 with a catalog key, not a 500.
        Microsoft.EntityFrameworkCore.DbUpdateException e
            when e.GetBaseException().Message.Contains("UQ_RoleAssignment_User", StringComparison.Ordinal) =>
            (StatusCodes.Status409Conflict, ErrorCodes.SecurityConflict,
             "Цю роль користувачу щойно призначив хтось інший: перечитайте ролі користувача й збережіть ще раз.",
             new Dictionary<string, object?>
             {
                 ["messageKey"] = "err.ECR-SEC-0409.roleAssignmentConflict",
             }),

        ConcurrencyConflictException e =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⚠ The catalog encodes HTTP in the code itself (`ECR-<DOMAIN>-<HTTP><sequence>`),
        // and four codes go beyond 422. Parsing the number out of the string would be
        // clever and brittle: `4223` is 422, while `0503` is 503, and one mistake in
        // the parsing rule would silently reassign the status of the whole catalog.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.PasswordChangeRequired =>
            (StatusCodes.Status428PreconditionRequired, e.ErrorCode, e.Message, e.Details),

        BusinessRuleException e when e.ErrorCode == ErrorCodes.AccountLocked =>
            (StatusCodes.Status423Locked, e.ErrorCode, e.Message, e.Details),

        // ⛔ The same class of mismatch as `ECR-ROW-0409`/`ECR-RPT-0409`
        // below: the code digits are OUR response status, and `ECR-AUTH-0429` without
        // its own arm would arrive via the general `BusinessRuleException` as 422
        // "data invalid" — i.e. the client would learn about an exhausted limit as an
        // input error, with no hint that it just needs to wait.
        //
        // ⚠ Today this code is thrown not as an exception but by the rate limiter itself
        // (`LoginRateLimiting.WriteProblemAsync` writes `problem+json` directly —
        // a rejected request must not go through the pipeline, to save which
        // the limit exists). The arm exists anyway, for the same reason as
        // `SourceAuthenticationException` below: without it the same code,
        // thrown from a synchronous path, would return a wrong status.
        BusinessRuleException e when e.ErrorCode is ErrorCodes.TooManyLoginAttempts or ErrorCodes.TooManyRequests =>
            (StatusCodes.Status429TooManyRequests, e.ErrorCode, e.Message, e.Details),

        BusinessRuleException e when e.ErrorCode is ErrorCodes.Archiving or ErrorCodes.SourceUnavailable =>
            (StatusCodes.Status503ServiceUnavailable, e.ErrorCode, e.Message, e.Details),

        // ⛔ `ECR-ROW-0409` reached the client as 422: the code names a row key
        // conflict (already exists, limit exhausted, the table does not accept new
        // rows), while the general arm below returned it as an input error.
        // A client that reads the HTTP status before the code (a typical grid error
        // handling pattern) saw "data invalid" instead of "try another key".
        BusinessRuleException e when e.ErrorCode == ErrorCodes.RowDuplicate =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⚠ A source authentication refusal today reaches only the background
        // job (collection is queued, `202`), and does not reach HTTP. The arm
        // exists anyway: without it the same exception, thrown from a synchronous
        // path, would give a `500` with meaningless text — the worst of
        // possible responses exactly where the cause is known precisely.
        //
        // ⛔ `502`, not `503`, and the code digits repeat this (`ECR-INT-0502`).
        // 503 promises "try later" — but an authentication refusal does not go away
        // on repetition. 401 would tell the client "log in", although
        // it is not the client that is being refused, but us.
        SourceAuthenticationException e =>
            (StatusCodes.Status502BadGateway, e.ErrorCode, e.Message, e.Details),

        // ⛔ The same class of mismatch as `ECR-RPT-4091` above: the code digits
        // mean our HTTP status, and "this reference already exists" is a conflict, not an
        // input error. A client that reads the status before the code would show
        // "data invalid" where the correct answer is "the code is already taken".
        BusinessRuleException e when e.ErrorCode == ErrorCodes.RegistryDefDuplicate =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ Permits PM-03: "a permit type with this code already exists" (`ECR-PRM-4091`) — a state conflict, like `ECR-REG-4091`.
        // ⚠ The suffix rule below catches this code too; the arm is an explicit name, not the only support.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.PermitTypeDuplicate =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ Permits PM-03: "the type is in use" (`ECR-PRM-4094`) — a conflict with the type state, not invalid data.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.PermitTypeInUse =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ Permits PRMG: "a group with this code already exists" (`ECR-PRM-4097`) and "the group is in use, deactivation only"
        // (`ECR-PRM-4098`) - state conflicts, not invalid data. ⚠ Without explicit arms BusinessRuleException goes as 422.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.PermitGroupDuplicate =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        BusinessRuleException e when e.ErrorCode == ErrorCodes.PermitGroupInUse =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ Permits PM-09: "the binding already exists" (`ECR-PRM-4101`) — a state conflict: the sheet table is already taken or the code is taken.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.PermitBindingDuplicate =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ Permits PM-09b: "the sheet edit is held by a binding" (`ECR-PRM-4102`) — a template state conflict, not invalid data.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.PermitBindingBlocksSheetChange =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ RT-10a (FEATURE-REGISTRY-TABLES §7.2): "another record already has these key values" —
        // a state conflict, not invalid data: repeating the request is pointless, the key must be changed or
        // the validity window of that record closed. ⚠ The suffix rule below catches this code too, so
        // the arm is an explicit name, not the only support: the mutation "remove only the arm" does not break 409, what breaks it is
        // "remove the arm and the suffix rule" (verified by `RegistryKeyConflictHttpTests`).
        BusinessRuleException e when e.ErrorCode == ErrorCodes.RegistryKeyConflict =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ RT-14 (D-166): "the record was changed after you opened it" — a state conflict, like
        // 4092. In a batch this is a row error (200), but the same code will be thrown by `POST …/entries` with
        // `baseVersion` (RT-10a/17a) — and it must arrive as 409, not 422. An explicit name next to the suffix rule.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.RegistryEntryChanged =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ NAE node types (human 03.11, Q3): "the NAE number is already taken in its area" (`ECR-REG-4094`) — a state conflict, not
        // invalid data: repeating is pointless, a different number or a different node location is needed.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.NaeCodeTaken =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ The same family, and the arm appeared together with the route
        // `DELETE /registries/{code}/entries/{id}` (directive №15, BE-01):
        // until then `ECR-REG-0409` did not reach HTTP at all — the handler existed,
        // there was nothing to call it from. "N cells reference the record" is a
        // state conflict, not invalid request data: repeating the request is pointless,
        // the record must be closed with a date. A client that looks at the status before the
        // code would show "check your input" where there is nothing to enter.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.RegistryEntryInUse =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ The same class as `ECR-REG-0409` above, and the same scenario
        // (directive №15, BE-27): "N points have already been collected under the mapping" — a state
        // conflict, not invalid request data. Repeating the deletion is pointless, the mapping
        // must be suspended. The suffix rule below does not reach here: it
        // looks only at `DomainException`, while the collected-point counter is known to the
        // handler, not the entity.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.EntityFieldMapStateConflict =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // The same class as `ECR-RPT-4091` above: the period policy code is
        // the selection address in the project creation form (T6/#37), and a duplicate must
        // read as "this code is taken", not as an input error.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.PeriodPolicyDuplicate =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ The same class as `ECR-PRD-4091` above: a second record with the same
        // role/project code failed on a unique DB index WITHOUT any branch
        // here — `DbUpdateException` is not mapped at all, and the exception went to the
        // fallback below as a bare `500`. The code digits are our HTTP status, and
        // a "duplicate" is a conflict, not an input error (integration-pending
        // fix findings 1-3).
        BusinessRuleException e when e.ErrorCode is ErrorCodes.SecurityConflict or ErrorCodes.ProjectDuplicate =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⚠ The same class as `ECR-ROW-0409`/`ECR-RPT-0409` above: the queue
        // or source state does not allow the action — a state conflict, not invalid request data
        // (directive №11, T10 #40; then BE-02, BE-30, data sources).
        BusinessRuleException e when e.ErrorCode == ErrorCodes.JobStateConflict =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ AN-108 / S2-05: the tab considers itself a different user than the cookie owner
        // (`SessionUserMiddleware`) — the session changed under it, a state conflict, not a lack of permission.
        // ⚠ The suffix rule below catches this code too (`-0409`); the arm is an explicit name, not the only support.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.SessionUserMismatch =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ The same suffix rule as for `DomainException` below: without it
        // `ECR-UOM-4091`, `ECR-USR-0409`, `ECR-CALC-0409`, `ECR-TMPL-0409` and
        // `ECR-PRD-0409` from handlers went as 422, although §7 says 409.
        BusinessRuleException e when IsConflictCode(e.ErrorCode) =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⚠ RT-17a (FR-8.18): a violated reference rule of level `Error` — the data contradicts the rule,
        // not someone else's change, so 422, not the 409 of the neighbouring `4092`/`4093`. An explicit arm next to them so that
        // `-4221` is not read as a missed conflict; the list of violations is in the `violations` detail.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.RegistryRuleViolation =>
            (StatusCodes.Status422UnprocessableEntity, e.ErrorCode, e.Message, e.Details),

        // ⛔ D-210: the "View as" target is forbidden by POLICY (bootstrap or dangerous permissions) —
        // the request is correct, the permission to view refuses, hence 403. Without this arm — 422 below.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.SimulationTargetForbidden =>
            (StatusCodes.Status403Forbidden, e.ErrorCode, e.Message, e.Details),

        // ⛔ HSE301 C5b (D-215): unbinding the last source of a `Formula` column of a published
        // version is a conflict with the version STATE, not invalid data: a new source must be bound
        // first. ⚠ The suffix rule above catches this code too (`-4091`), so the arm is an explicit name,
        // as in `RegistryKeyConflict`, not the only support.
        BusinessRuleException e when e.ErrorCode == ErrorCodes.LastSourceOfPublishedColumn =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ L7-01: a guard of the recursive expression-tree walk stack. The expression is the same and
        // the refusal is the same, so this is a verdict on the input (422), not a server failure (500). The type
        // is sealed and in `src/` is thrown only by the expression-tree walk guards
        // (`AstTraversalRecursionCoverageTests` demands exactly that), so the arm is on the type. The exception
        // text does not go out: the detail is only a catalog key.
        InsufficientExecutionStackException =>
            (StatusCodes.Status422UnprocessableEntity, ErrorCodes.ExpressionTooComplex,
             "Вираз занадто складний для обробки. Розбийте його на кілька формул.", ExpressionTooComplexDetails),

        BusinessRuleException e =>
            (StatusCodes.Status422UnprocessableEntity, e.ErrorCode, e.Message, e.Details),

        // ⛔ B151/B165: "a document of this template already exists in the project" (`ECR-DOC-4092`) — a conflict with the project state, not
        // invalid data. ⚠ The suffix rule below catches this code too (`-4092`); the arm is an explicit name, not the only support.
        DomainException e when e.ErrorCode == ErrorCodes.DocumentExistsForTemplate =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ P-1129-ACCESS: owner mode is not enabled while there is something submitted or handed over (`ECR-PRJ-4091`) — project state.
        DomainException e when e.ErrorCode == ErrorCodes.ProjectAccessModeBusy =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        // ⛔ A rule, not an arm per code: `Ecr.Domain` entities throw a bare
        // `DomainException`, and every `…-0409` (`DOC`, `TMPL`, `CALC`, `PRD`, `RPT`)
        // without its own arm arrived as 422 — "data invalid" where there is
        // nothing to enter. §7 of the contract says 409 for all of them. Over real HTTP this was
        // visible on `PUT /projects/{id}/timezone` after activation.
        // ⚠ This is not parsing a number out of the code, which the comment above warns against: it matches
        // only `-0409` and `-409<digit>`; `-0422` or `-4223` do not get here.
        DomainException e when IsConflictCode(e.ErrorCode) =>
            (StatusCodes.Status409Conflict, e.ErrorCode, e.Message, e.Details),

        DomainException e =>
            (StatusCodes.Status422UnprocessableEntity, e.ErrorCode, e.Message, e.Details),

        // ⛔ E1-06 (X5-03): Kestrel's `BadHttpRequestException` is the CLIENT's fault, not the server's: a body over the limit
        // (`MaxRequestBodySize`, `[RequestSizeLimit]`) gives 413, a broken/malformed body or headers — 400.
        // Without the arm this was a 500 `ECR-SYS-0500` with Error in the journal for an ordinary request with an oversized file.
        // ⚠ The code is the existing `ECR-REQ-0422` (like `InvalidModelStateResponseFactory` in `Program.cs`), the status comes from
        // the exception itself; the exception text does not go to the client.
        Microsoft.AspNetCore.Http.BadHttpRequestException e =>
            e.StatusCode == StatusCodes.Status413PayloadTooLarge
                ? (StatusCodes.Status413PayloadTooLarge, ErrorCodes.RequestInvalid,
                   "Тіло запиту перевищує дозволений розмір.", RequestTooLargeDetails)
                // ✎ debt-1109 x3: a PUT/POST without a body or with a foreign Content-Type — 415 with the status from
                // `UnsupportedMediaTypeRefusalFilter`, not a bare 415 without `errorCode`.
                : e.StatusCode == StatusCodes.Status415UnsupportedMediaType
                ? (StatusCodes.Status415UnsupportedMediaType, ErrorCodes.RequestInvalid,
                   "Запит не відповідає очікуваній формі: тіло відсутнє або не JSON.", MalformedRequestDetails)
                : (StatusCodes.Status400BadRequest, ErrorCodes.RequestInvalid,
                   "Запит не відповідає очікуваній формі: перевірте типи полів і синтаксис JSON.",
                   MalformedRequestDetails),

        // The triggers refuse to change a published version. The handlers do it earlier with the version's name; a path that would not
        // must still say what is refused and what to do, not "internal error".
        _ when Ecr.Infrastructure.Persistence.FrozenStructureRefusal.Is(exception) =>
            (StatusCodes.Status409Conflict, "ECR-TMPL-0409",
             "The structure of a published or withdrawn template version cannot be changed. Clone the version, change the draft and publish it.",
             new Dictionary<string, object?>
             {
                 ["messageKey"] = "err.ECR-TMPL-0409.frozenByDatabase",
             }),

        // ⛔ R5-E1/E1-04: a temporary DB failure is not an "internal error" but "try later". Exhausted
        // `EnableRetryOnFailure` retries (deadlock 1205), command timeout (-2) and connection drop/unavailability
        // used to go to the 500 fallback `ECR-SYS-0500`. The code is the same `ECR-SYS-0503`
        // ("service unavailable", like `schedulerNotConfigured`), the cause is distinguished by `messageKey`;
        // `Retry-After` is set by `WriteAsync`. The SQL exception text does not go to the client (FR-6.11).
        _ when IsTransientDatabaseFailure(exception) =>
            (StatusCodes.Status503ServiceUnavailable, ErrorCodes.Archiving,
             "База даних тимчасово зайнята або недоступна; спробуйте за кілька секунд.", DatabaseBusyDetails),

        // ⚠ The sentence is constant (FR-6.11), but goes to the client from the CATALOG: the Ukrainian one
        // stays as a fallback and for the journal, as in the rest of the throws with a key.
        _ => (StatusCodes.Status500InternalServerError, ErrorCodes.Internal,
              "Внутрішня помилка. Зверніться до адміністратора з ідентифікатором кореляції.", InternalDetails),
    };

    /// <summary>
    /// <c>problem+json</c> members written by the pipeline itself: standard ones (RFC 9457
    /// §3.1) and two of ours. Exception details do not override them (B-06).
    /// </summary>
    /// <remarks>
    /// ⚠ Case-insensitive: <c>"Detail"</c> next to <c>"detail"</c> are
    /// formally two different keys, but a client that maps them into fields
    /// case-insensitively would get the same collision.
    /// </remarks>
    internal static readonly IReadOnlySet<string> ReservedMembers = new HashSet<string>(
        ["type", "title", "status", "detail", "instance", "errorCode", "correlationId"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Suffix of domain "state conflict" codes (<c>ECR-&lt;DOMAIN&gt;-0409</c>).</summary>
    private const string ConflictCodeSuffix = "-0409";

    /// <summary>
    /// State conflict code: <c>…-0409</c> or sequential <c>…-409N</c>
    /// (<c>ECR-UOM-4091</c>, <c>ECR-REG-4091</c>).
    /// </summary>
    private static bool IsConflictCode(string code) =>
        code.EndsWith(ConflictCodeSuffix, StringComparison.Ordinal)
        || (code.Length >= 5
            && string.CompareOrdinal(code, code.Length - 5, "-409", 0, 4) == 0
            && char.IsAsciiDigit(code[^1]));

    /// <summary>Detail of <c>ECR-EXPR-0422</c>: catalog key <c>expr.tooComplex</c> (en/ru/kz already in the seed).</summary>
    private static readonly IReadOnlyDictionary<string, object?> ExpressionTooComplexDetails =
        new Dictionary<string, object?> { [MessageKeyDetailName] = "expr.tooComplex" };

    /// <summary>Скільки секунд радити клієнтові почекати після тимчасового збою БД (<c>Retry-After</c>).</summary>
    internal const int DatabaseBusyRetryAfterSeconds = 5;

    /// <summary>
    /// Numbers of <see cref="Microsoft.Data.SqlClient.SqlException"/> that mean a temporary failure, not a request
    /// error: command timeout, deadlock, lock timeout and network/connection availability (the list
    /// matches what the SQL Server provider's <c>EnableRetryOnFailure</c> retries on).
    /// </summary>
    private static readonly System.Collections.Frozen.FrozenSet<int> TransientSqlNumbers = System.Collections.Frozen.FrozenSet.ToFrozenSet(new[]
    {
        -2,     // command/connection timeout (client)
        2,      // server not found or unavailable (E1-05)
        40,     // could not open a connection to SQL Server (E1-05)
        53,     // network path (named pipes) not found (E1-05)
        64,     // network name is no longer available
        233,    // connection established but dropped during login
        121,    // semaphore timeout: network drop during the request (E1-05)
        1205,   // deadlock victim
        Infrastructure.Persistence.SqlStallClassifier.JobTargetNotLockedNumber, // the same on the lock of a job target
        8645,   // PSS-12: memory grant wait timeout (server) — the Api does not retry it but answers 503
        8642,   // the server could not start the threads of a parallel query (seen when a hundred people open documents at once)
        1222,   // lock request timeout exceeded
        Infrastructure.Persistence.LockWaitGuard.JobTargetLockTimeoutNumber, // the same on the lock of a job target
        4060,   // database unavailable during failover
        10053,  // connection aborted by the software on the host
        10054,  // connection reset by the remote host
        10060,  // network connection timeout
        10061,  // connection refused: SQL Server is not listening on the port (E1-05)
        10928,  // resource limit
        10929,  // resource limit
        40197,  // service error while processing
        40501,  // service busy
        40613,  // database temporarily unavailable
        49918,  // insufficient resources
        49919,  // insufficient resources
        49920,  // insufficient resources
    });

    /// <summary>
    /// Whether this is a temporary DB failure: exhausted EF retries or a <see cref="Microsoft.Data.SqlClient.SqlException"/> with
    /// a temporary number (a SqlClient timeout is <c>Number == -2</c>) — anywhere in the InnerException chain.
    /// ⚠ A bare <see cref="TimeoutException"/> is deliberately NOT here: it is thrown by SMTP and HTTP sources too, and "the database
    /// is busy" would be untrue for them.
    /// </summary>
    /// <param name="exception">Pipeline exception.</param>
    internal static bool IsTransientDatabaseFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                // ⛔ E1-05: an exhausted SqlClient connection pool throws NOT a `SqlException` but an `InvalidOperationException`
                // ("Timeout expired … prior to obtaining a connection from the pool"): the request did not get a connection because
                // all are busy — this is "try later", not an internal error. It is recognized by the SqlClient
                // message (it has no other marker); other `InvalidOperationException`s stay 500.
                case InvalidOperationException pool when IsPoolExhausted(pool):
                    return true;
                case Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException:
                    return true;
                case Microsoft.Data.SqlClient.SqlException sql
                    when sql.Errors.Cast<Microsoft.Data.SqlClient.SqlError>().Any(e => TransientSqlNumbers.Contains(e.Number))
                         || TransientSqlNumbers.Contains(sql.Number):
                    return true;
            }
        }

        return false;
    }

    /// <summary>Kind of temporary DB failure for the metric tag <c>ecr.db.busy.count</c> (closed list).</summary>
    internal static string DatabaseBusyKind(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case Microsoft.Data.SqlClient.SqlException sql when sql.Number is -2 or 8645:
                    return "timeout";
                case Microsoft.Data.SqlClient.SqlException sql when Infrastructure.Persistence.SqlStallClassifier.IsDeadlock(sql):
                    return "deadlock";
                case Microsoft.Data.SqlClient.SqlException sql when Infrastructure.Persistence.LockWaitGuard.IsLockWaitTimeout(sql):
                    return "lockTimeout";
                case InvalidOperationException pool when IsPoolExhausted(pool):
                    return "pool";
            }
        }

        return "other";
    }

    /// <summary>Чи це відмова SqlClient «пул з'єднань вичерпано» (повідомлення містить фразу про отримання з'єднання з пулу).</summary>
    private static bool IsPoolExhausted(InvalidOperationException exception)
        => exception.Message.Contains("obtaining a connection from the pool", StringComparison.OrdinalIgnoreCase);

    /// <summary>Detail of 413: catalog key <c>err.ECR-REQ-0422.requestTooLarge</c>.</summary>
    private static readonly IReadOnlyDictionary<string, object?> RequestTooLargeDetails =
        new Dictionary<string, object?> { [MessageKeyDetailName] = "err.ECR-REQ-0422.requestTooLarge" };

    /// <summary>Detail of 400 for a malformed request: the same key as in `InvalidModelStateResponseFactory`.</summary>
    private static readonly IReadOnlyDictionary<string, object?> MalformedRequestDetails =
        new Dictionary<string, object?> { [MessageKeyDetailName] = "err.ECR-REQ-0422.malformedRequest" };

    /// <summary>Detail of 503 for a temporary DB failure: only a catalog key (with its own <c>.title</c>).</summary>
    private static readonly IReadOnlyDictionary<string, object?> DatabaseBusyDetails =
        new Dictionary<string, object?> { [MessageKeyDetailName] = "err.ECR-SYS-0503.databaseBusy" };

    /// <summary>Detail of 500: only a catalog key, no exception data.</summary>
    private static readonly IReadOnlyDictionary<string, object?> InternalDetails =
        new Dictionary<string, object?> { [MessageKeyDetailName] = "err.ECR-SYS-0500.contactAdmin" };
}
