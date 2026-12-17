// tests/Ecr.Api.Tests/Security/RejectTrashedSourceTests.cs
using System.Reflection;
using Ecr.Api.Controllers;
using Ecr.Api.Security;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.External;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Security;

/// <summary>
/// L-рев'ю #1300 MED-4: з'єднання, сутність чи потік у кошику не змінюються, не вмикаються, не синхронізуються й не
/// запускаються за ідентифікатором — ОДИН сторож <see cref="RejectTrashedSourceAttribute"/> на кожному такому шляху.
/// </summary>
/// <remarks>
/// Перший тест — по кожному шляху (рефлексія маршрутів): новий шлях змін за <c>{id}</c> без сторожа червоніє тут. Мутація:
/// прибрати атрибут з <see cref="SourcesController"/> — червоніють рядки <c>api/v1/sources/{id}/…</c>; у сторожі пропустити
/// перевірку — червоніє <c>У_кошику_404_*</c>.
/// </remarks>
public sealed class RejectTrashedSourceTests
{
    private static readonly (Type Controller, string Prefix, SourceDeletionKind Kind)[] Guarded =
    [
        (typeof(DataSourcesController), "data-sources/{id", SourceDeletionKind.DataSource),
        (typeof(SourceObjectsController), "data-sources/{id", SourceDeletionKind.DataSource),
        (typeof(SourceEventsController), "data-sources/{id", SourceDeletionKind.DataSource),
        (typeof(SourcesController), "sources/{id", SourceDeletionKind.SourceEntity),
        (typeof(SourceEventsController), "sources/{id", SourceDeletionKind.SourceEntity),
        (typeof(CalcSubjectsController), "calc-subjects/{id", SourceDeletionKind.CalcSubject),
    ];

    /// <summary>Усі дії змін за <c>{id}</c> з'єднання, сутності чи потоку: «контролер.дія → маршрут → вид».</summary>
    public static TheoryData<string, string, SourceDeletionKind> Paths()
    {
        var data = new TheoryData<string, string, SourceDeletionKind>();
        foreach (var (controller, prefix, kind) in Guarded)
        {
            var classRoute = controller.GetCustomAttribute<RouteAttribute>()?.Template ?? string.Empty;
            foreach (var method in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                foreach (var http in method.GetCustomAttributes<HttpMethodAttribute>())
                {
                    if (http.HttpMethods.All(m => m is "GET" or "HEAD"))
                    {
                        continue;
                    }

                    var route = string.IsNullOrEmpty(http.Template) ? classRoute : $"{classRoute}/{http.Template}";
                    var tail = route.StartsWith("api/v1/", StringComparison.Ordinal) ? route["api/v1/".Length..] : route;
                    if (tail.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        data.Add($"{controller.Name}.{method.Name}", route, kind);
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Paths))]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public void Кожен_шлях_змін_за_id_під_сторожем_кошика(string action, string route, SourceDeletionKind kind)
    {
        var (controllerName, methodName) = (action.Split('.')[0], action.Split('.')[1]);
        var controller = Guarded.First(g => g.Controller.Name == controllerName).Controller;
        var method = controller.GetMethods().First(m => m.Name == methodName);
        var guard = method.GetCustomAttributes<RejectTrashedSourceAttribute>().FirstOrDefault(a => a.Body is null)
                    ?? controller.GetCustomAttributes<RejectTrashedSourceAttribute>().FirstOrDefault(a => a.Body is null);

        Assert.True(guard is not null, $"{action} ({route}) без [RejectTrashedSource]");
        Assert.Equal(kind, guard!.Kind);
    }

    /// <summary>
    /// Ідентифікатор у ТІЛІ: кожна дія змін будь-якого контролера, тіло якої (чи елементи його колекцій) несе
    /// <c>SourceEntityId</c>, <c>DataSourceId</c> чи <c>CalcSubjectId</c>, — «контролер.дія → властивість → вид».
    /// </summary>
    public static TheoryData<string, string, SourceDeletionKind> BodyPaths()
    {
        var names = new Dictionary<string, SourceDeletionKind>(StringComparer.Ordinal)
        {
            ["SourceEntityId"] = SourceDeletionKind.SourceEntity,
            ["DataSourceId"] = SourceDeletionKind.DataSource,
            ["CalcSubjectId"] = SourceDeletionKind.CalcSubject,
        };
        var data = new TheoryData<string, string, SourceDeletionKind>();
        foreach (var controller in typeof(SourcesController).Assembly.GetTypes()
                     .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract && t != typeof(SourceDeletionController))
                     .OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            foreach (var method in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                         .OrderBy(m => m.Name, StringComparer.Ordinal))
            {
                if (!method.GetCustomAttributes<HttpMethodAttribute>().Any(h => h.HttpMethods.Any(m => m is not ("GET" or "HEAD"))))
                {
                    continue;
                }

                foreach (var body in method.GetParameters().Where(p => p.GetCustomAttribute<FromBodyAttribute>() is not null))
                {
                    foreach (var (name, kind) in names)
                    {
                        if (Carries(body.ParameterType, name))
                        {
                            data.Add($"{controller.Name}.{method.Name}", name, kind);
                        }
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BodyPaths))]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public void Кожне_створення_й_привязка_з_id_у_тілі_під_сторожем_кошика(string action, string property, SourceDeletionKind kind)
    {
        var (controllerName, methodName) = (action.Split('.')[0], action.Split('.')[1]);
        var controller = typeof(SourcesController).Assembly.GetTypes().Single(t => t.Name == controllerName);
        var guards = controller.GetMethods().Where(m => m.Name == methodName)
            .SelectMany(m => m.GetCustomAttributes<RejectTrashedSourceAttribute>()).ToList();

        Assert.True(
            guards.Any(g => g.Kind == kind && g.Body == property),
            $"{action}: тіло несе {property}, а [RejectTrashedSource(SourceDeletionKind.{kind}, Body = \"{property}\")] немає");
    }

    [Fact]
    public void Перелік_шляхів_тіла_не_порожній()
        => Assert.True(BodyPaths().Count >= 10, $"знайдено лише {BodyPaths().Count} шляхів тіла — рефлексія тіл зламалась");

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Ідентифікатор_у_тілі_й_у_колекції_тіла_в_кошику_404_і_дія_не_виконується()
    {
        var store = Substitute.For<ISourceDeletionStore>();
        store.IsTrashedAsync(SourceDeletionKind.SourceEntity, 42, Arg.Any<CancellationToken>()).Returns(true);
        var guard = new RejectTrashedSourceAttribute(SourceDeletionKind.SourceEntity) { Body = "SourceEntityId" };
        var ran = false;
        Task<ActionExecutedContext> Next()
        {
            ran = true;
            return Task.FromResult<ActionExecutedContext>(null!);
        }

        var direct = Context(store, HttpMethods.Post, 0);
        direct.ActionArguments["request"] = new { SourceEntityId = 42, SourceField = "x" };
        await Assert.ThrowsAsync<NotFoundException>(() => guard.OnActionExecutionAsync(direct, Next));

        var nested = Context(store, HttpMethods.Put, 5);
        nested.ActionArguments["request"] = new { Sources = new[] { new { SourceEntityId = 7 }, new { SourceEntityId = 42 } } };
        await Assert.ThrowsAsync<NotFoundException>(() => guard.OnActionExecutionAsync(nested, Next));
        Assert.False(ran);

        var live = Context(store, HttpMethods.Post, 0);
        live.ActionArguments["request"] = new { SourceEntityId = 7 };
        await guard.OnActionExecutionAsync(live, Next);
        Assert.True(ran);
    }

    private static bool Carries(Type type, string name)
    {
        if (type.GetProperty(name) is { } own && Nullable.GetUnderlyingType(own.PropertyType) is var under
            && (own.PropertyType == typeof(int) || under == typeof(int)))
        {
            return true;
        }

        return type.GetProperties().Any(p => p.PropertyType != typeof(string)
                                             && p.PropertyType.IsGenericType
                                             && typeof(System.Collections.IEnumerable).IsAssignableFrom(p.PropertyType)
                                             && p.PropertyType.GetGenericArguments()[0].GetProperty(name)?.PropertyType == typeof(int));
    }

    [Fact]
    public void Перелік_шляхів_не_порожній()
        => Assert.True(Paths().Count >= 20, $"знайдено лише {Paths().Count} шляхів — рефлексія маршрутів зламалась");

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task У_кошику_404_sourceDeleted_і_дія_не_виконується()
    {
        var store = Substitute.For<ISourceDeletionStore>();
        store.IsTrashedAsync(SourceDeletionKind.SourceEntity, 41, Arg.Any<CancellationToken>()).Returns(true);
        var context = Context(store, HttpMethods.Put, 41);
        var ran = false;

        var ex = await Assert.ThrowsAsync<NotFoundException>(() => new RejectTrashedSourceAttribute(SourceDeletionKind.SourceEntity)
            .OnActionExecutionAsync(context, () =>
            {
                ran = true;
                return Task.FromResult<ActionExecutedContext>(null!);
            }));

        Assert.False(ran);
        Assert.Equal(SourceDeleteKeys.AlreadyDeleted, ex.Details!["messageKey"]);
    }

    [Theory]
    [InlineData("PUT", false)]
    [InlineData("GET", true)]
    public async Task Живий_обʼєкт_і_читання_кошика_проходять(string method, bool trashed)
    {
        var store = Substitute.For<ISourceDeletionStore>();
        store.IsTrashedAsync(Arg.Any<SourceDeletionKind>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(trashed);
        var ran = false;

        await new RejectTrashedSourceAttribute(SourceDeletionKind.CalcSubject).OnActionExecutionAsync(
            Context(store, method, 77),
            () =>
            {
                ran = true;
                return Task.FromResult<ActionExecutedContext>(null!);
            });

        Assert.True(ran);
    }

    /// <summary>
    /// ⛔ S-8 (аудит 17.12): користувач без прав джерел і розрахунку не дізнається від сторожа, що об'єкт у кошику: дія йде до
    /// обробника (той відмовить 403 за правом), а не 404 «у кошику» до перевірки права.
    /// </summary>
    /// <remarks>Мутація (червоніє): без <c>MayKnowTrashAsync</c> — 404 <c>sourceDeleted</c> до права.</remarks>
    [Theory]
    [InlineData(SourceDeletionKind.DataSource)]
    [InlineData(SourceDeletionKind.CalcSubject)]
    [Trait("Finding", "S-8")]
    public async Task Без_прав_джерел_сторож_не_розкриває_кошик(SourceDeletionKind kind)
    {
        var store = Substitute.For<ISourceDeletionStore>();
        store.IsTrashedAsync(kind, 41, Arg.Any<CancellationToken>()).Returns(true);
        var ran = false;

        await new RejectTrashedSourceAttribute(kind).OnActionExecutionAsync(
            Context(store, HttpMethods.Post, 41, new AccessBuilder { UserId = 9 }.Permission("Document.View")),
            () =>
            {
                ran = true;
                return Task.FromResult<ActionExecutedContext>(null!);
            });

        Assert.True(ran);
        await store.DidNotReceiveWithAnyArgs().IsTrashedAsync(default, default, default);
    }

    private static ActionExecutingContext Context(
        ISourceDeletionStore store, string method, int id, AccessBuilder? caller = null)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns((caller ?? new AccessBuilder { UserId = 9 }.Permission("Integration.Manage")).Build());
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(store).AddSingleton(user).AddSingleton(access).BuildServiceProvider(),
        };
        http.Request.Method = method;
        var route = new RouteData();
        route.Values["id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new ActionExecutingContext(
            new ActionContext(http, route, new ActionDescriptor()), [], new Dictionary<string, object?>(), controller: new object());
    }
}
