// src/Ecr.Api/Middleware/AdminBypassReadMiddleware.cs
using Ecr.Application.Security;

namespace Ecr.Api.Middleware;

/// <summary>
/// ✎ AC-45: запит, що лише читає, обходів адміністратора не веде — побачити, що закриту комірку можна правити, ще не означає
/// її правити (відкриття документа інколи створює екземпляри, тобто комітить транзакцію).
/// </summary>
/// <param name="next">Наступний обробник.</param>
public sealed class AdminBypassReadMiddleware(RequestDelegate next)
{
    /// <summary>Знімає журнал обходів з обліку для безпечних методів.</summary>
    /// <param name="context">Контекст запиту.</param>
    /// <param name="journal">Журнал обходів запиту (Scoped).</param>
    public Task InvokeAsync(HttpContext context, AdminBypassJournal journal)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(journal);

        if (HttpMethods.IsGet(context.Request.Method)
            || HttpMethods.IsHead(context.Request.Method)
            || HttpMethods.IsOptions(context.Request.Method))
        {
            journal.Disarm();
        }

        return next(context);
    }
}
