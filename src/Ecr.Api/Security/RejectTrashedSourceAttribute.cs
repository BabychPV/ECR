using System.Collections;
using System.Globalization;
using System.Reflection;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Security;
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
/// <para>
/// З <see cref="Body"/> — те саме для ідентифікатора в ТІЛІ запиту (створення й прив'язки: мапи поля, подій, вікна рядків,
/// розклад, сутність на з'єднанні, потік на сутності, вхід потоку): властивість з цим ім'ям на аргументі дії або на
/// елементах його колекцій (<c>Sources[].SourceEntityId</c>). Друга лінія — пошук цілі в сховищах обробників теж не бачить
/// об'єктів у кошику (<c>FindSourceEntityAsync</c>, <c>IDataSourceStore.FindAsync</c>, <c>FindViewAsync</c>).
/// </para>
/// <param name="kind">Що означає ідентифікатор.</param>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true)]
public sealed class RejectTrashedSourceAttribute(SourceDeletionKind kind) : Attribute, IAsyncActionFilter
{
    /// <summary>Що означає <c>id</c> маршруту.</summary>
    public SourceDeletionKind Kind { get; } = kind;

    /// <summary>Ім'я властивості тіла з ідентифікатором; <c>null</c> — значення маршруту <see cref="Route"/>.</summary>
    public string? Body { get; init; }

    /// <summary>
    /// ✎ fx-source-delete-followups AC-2: ім'я параметра маршруту з ідентифікатором (типово <c>id</c>) — шлях на кшталт
    /// <c>…/{calcSubjectId}/…</c> під тим самим сторожем.
    /// </summary>
    public string Route { get; init; } = "id";

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        // ⛔ S-8 (аудит 17.12): про кошик знає лише той, хто бачить ці об'єкти (їхні читання кошик показують). Решті сторож не
        // відповідає «у кошику» ДО права обробника — інакше 404/403 розкривали б, які ідентифікатори в кошику; відмову дає обробник.
        if (!await MayKnowTrashAsync(context.HttpContext).ConfigureAwait(false))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var store = (ISourceDeletionStore)context.HttpContext.RequestServices.GetService(typeof(ISourceDeletionStore))!;
        if (Body is not null)
        {
            foreach (var bodyId in BodyIds(context.ActionArguments.Values, Body))
            {
                await RejectAsync(store, bodyId, context.HttpContext.RequestAborted).ConfigureAwait(false);
            }

            await next().ConfigureAwait(false);
            return;
        }

        var request = context.HttpContext.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
            && context.RouteData.Values.TryGetValue(Route, out var raw)
            && int.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            await RejectAsync(store, id, context.HttpContext.RequestAborted).ConfigureAwait(false);
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>Ідентифікатори з тіла: властивість <paramref name="name"/> аргументу або елементів його колекцій.</summary>
    /// <param name="arguments">Аргументи дії.</param>
    /// <param name="name">Ім'я властивості.</param>
    internal static IEnumerable<int> BodyIds(IEnumerable<object?> arguments, string name)
    {
        foreach (var argument in arguments)
        {
            if (argument is null || argument is string || argument.GetType().IsPrimitive)
            {
                continue;
            }

            foreach (var id in Read(argument, name))
            {
                yield return id;
            }

            foreach (var property in argument.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.PropertyType != typeof(string) && typeof(IEnumerable).IsAssignableFrom(property.PropertyType)
                    && property.GetIndexParameters().Length == 0 && property.GetValue(argument) is IEnumerable items)
                {
                    foreach (var item in items)
                    {
                        if (item is not null)
                        {
                            foreach (var id in Read(item, name))
                            {
                                yield return id;
                            }
                        }
                    }
                }
            }
        }
    }

    private static IEnumerable<int> Read(object target, string name)
    {
        var value = target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)?.GetValue(target);
        if (value is int id)
        {
            yield return id;
        }
    }

    /// <summary>
    /// Чи може користувач знати про кошик джерел: має хоч одне глобальне право, з яким джерела й потоки читають чи ними
    /// керують (<c>Integration.*</c>, <c>Calculation.ManageSourceBinding</c>, <c>Calculation.View</c> без області — ним обробники потоків
    /// перевіряють КОЖНУ дію — і глобальні права розрахунку) — для них сторож як доти.
    /// </summary>
    private async Task<bool> MayKnowTrashAsync(HttpContext httpContext)
    {
        var services = httpContext.RequestServices;
        if (services.GetService(typeof(ICurrentUser)) is not ICurrentUser { UserId: { } userId }
            || services.GetService(typeof(IAccessDecisionService)) is not IAccessDecisionService access)
        {
            return false;
        }

        var profile = await access.BuildProfileAsync(userId, httpContext.RequestAborted).ConfigureAwait(false);
        return profile.Has("Integration.View") || profile.Has("Integration.Manage") || profile.Has("Integration.EditSchedule")
               || profile.Has("Calculation.ManageSourceBinding") || profile.Has("Calculation.View")
               || profile.Has("Calculation.EditFormula") || profile.Has("Calculation.EditRule")
               || profile.Has("Calculation.EditConstant") || profile.Has("Calculation.Publish")
               || profile.Has("Calculation.ReopenSubjectPeriod");
    }

    private async Task RejectAsync(ISourceDeletionStore store, int id, CancellationToken ct)
    {
        if (await store.IsTrashedAsync(Kind, id, ct).ConfigureAwait(false))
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
}
