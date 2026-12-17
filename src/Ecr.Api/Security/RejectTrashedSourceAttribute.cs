using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Ecr.Api.Security;

/// <summary>
/// ✎ L-рев'ю #1300 MED-4: ОДИН сторож для всіх змін, запусків, вмикань і синків за ідентифікатором з'єднання, сутності чи
/// потоку — об'єкт у кошику (сам чи разом із батьком) не змінюється й не запускається: 404 <c>sourceDeleted</c>.
/// </summary>
/// <remarks>
/// ⚠ Читання (GET/HEAD) не чіпає: кошик показує видалене. Ідентифікатор — значення маршруту <c>id</c>; дії без нього
/// (створення, перелік) сторож пропускає. «Відновити» й «Видалити» живуть в іншому контролері — під сторожем їх немає.
/// </remarks>
/// <param name="kind">Що означає <c>id</c> маршруту.</param>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class RejectTrashedSourceAttribute(SourceDeletionKind kind) : Attribute, IAsyncActionFilter
{
    /// <summary>Що означає <c>id</c> маршруту.</summary>
    public SourceDeletionKind Kind { get; } = kind;

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var request = context.HttpContext.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
            && context.RouteData.Values.TryGetValue("id", out var raw)
            && int.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            var store = (ISourceDeletionStore)context.HttpContext.RequestServices.GetService(typeof(ISourceDeletionStore))!;
            if (await store.IsTrashedAsync(Kind, id, context.HttpContext.RequestAborted).ConfigureAwait(false))
            {
                throw new NotFoundException(
                    ErrorCodes.SourceEntityNotFound, $"Об'єкт {Kind} {id} у кошику — спершу відновіть його.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = SourceDeleteKeys.AlreadyDeleted,
                        ["id"] = id.ToString(CultureInfo.InvariantCulture),
                        ["deleted"] = true,
                    });
            }
        }

        await next().ConfigureAwait(false);
    }
}
