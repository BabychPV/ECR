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
    /// <summary>
    /// ✎ fx-source-delete-followups AC-2: що в маршруті означає з'єднання, сутність чи потік — сегмент після префікса
    /// (<c>data-sources/{будь-яке ім'я}</c>) або параметр із таким ім'ям будь-де в маршруті.
    /// </summary>
    private static readonly (string Prefix, SourceDeletionKind Kind)[] Prefixes =
    [
        ("data-sources/{", SourceDeletionKind.DataSource),
        ("sources/{", SourceDeletionKind.SourceEntity),
        ("calc-subjects/{", SourceDeletionKind.CalcSubject),
    ];

    private static readonly Dictionary<string, SourceDeletionKind> ParameterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dataSourceId"] = SourceDeletionKind.DataSource,
        ["sourceEntityId"] = SourceDeletionKind.SourceEntity,
        ["calcSubjectId"] = SourceDeletionKind.CalcSubject,
    };

    /// <summary>
    /// Шляхи змін (не GET/HEAD) у <paramref name="controllers"/>, де маршрут несе ідентифікатор з'єднання, сутності чи
    /// потоку: «контролер.дія», маршрут, ім'я параметра, вид. Кошик (<see cref="SourceDeletionController"/>) — поза сторожем.
    /// </summary>
    /// <param name="controllers">Контролери.</param>
    internal static IEnumerable<(string Action, string Route, string Parameter, SourceDeletionKind Kind)> SourceRoutes(IEnumerable<Type> controllers)
    {
        foreach (var controller in controllers.Where(t => t != typeof(SourceDeletionController)).OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var classRoutes = controller.GetCustomAttributes<RouteAttribute>().Select(r => r.Template).DefaultIfEmpty(string.Empty).ToList();
            foreach (var method in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                         .OrderBy(m => m.Name, StringComparer.Ordinal))
            {
                foreach (var http in method.GetCustomAttributes<HttpMethodAttribute>())
                {
                    if (http.HttpMethods.All(m => m is "GET" or "HEAD"))
                    {
                        continue;
                    }

                    foreach (var route in classRoutes.Select(c => Combine(c, http.Template)).Distinct(StringComparer.Ordinal))
                    {
                        var tail = route.StartsWith("api/v1/", StringComparison.Ordinal) ? route["api/v1/".Length..] : route;
                        var found = new Dictionary<string, SourceDeletionKind>(StringComparer.OrdinalIgnoreCase);
                        foreach (var (prefix, kind) in Prefixes)
                        {
                            if (tail.StartsWith(prefix, StringComparison.Ordinal))
                            {
                                found[ParameterAt(tail, prefix.Length)] = kind;
                            }
                        }

                        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(route, @"\{\*{0,2}([A-Za-z_][A-Za-z0-9_]*)"))
                        {
                            if (ParameterNames.TryGetValue(m.Groups[1].Value, out var kind))
                            {
                                found[m.Groups[1].Value] = kind;
                            }
                        }

                        foreach (var (parameter, kind) in found)
                        {
                            yield return ($"{controller.Name}.{method.Name}", route, parameter, kind);
                        }
                    }
                }
            }
        }
    }

    /// <summary>Шляхи з <see cref="SourceRoutes"/>, на яких немає сторожа саме цього виду й саме цього параметра.</summary>
    /// <param name="controllers">Контролери.</param>
    internal static IReadOnlyList<string> Unguarded(IEnumerable<Type> controllers)
        => [.. SourceRoutes(controllers)
            .Where(r => !GuardOf(r.Action, controllers).Any(g => g.Body is null && g.Kind == r.Kind
                                                                 && string.Equals(g.Route, r.Parameter, StringComparison.OrdinalIgnoreCase)))
            .Select(r => $"{r.Action} ({r.Route}) → [RejectTrashedSource(SourceDeletionKind.{r.Kind}, Route = \"{r.Parameter}\")]")];

    private static IEnumerable<RejectTrashedSourceAttribute> GuardOf(string action, IEnumerable<Type> controllers)
    {
        var (controllerName, methodName) = (action.Split('.')[0], action.Split('.')[1]);
        var controller = controllers.First(t => t.Name == controllerName);
        return controller.GetMethods().Where(m => m.Name == methodName)
            .SelectMany(m => m.GetCustomAttributes<RejectTrashedSourceAttribute>())
            .Concat(controller.GetCustomAttributes<RejectTrashedSourceAttribute>());
    }

    private static string Combine(string? classRoute, string? template)
    {
        if (string.IsNullOrEmpty(template))
        {
            return classRoute ?? string.Empty;
        }

        if (template.StartsWith("~/", StringComparison.Ordinal) || template.StartsWith('/'))
        {
            return template.TrimStart('~', '/');
        }

        return string.IsNullOrEmpty(classRoute) ? template : $"{classRoute}/{template}";
    }

    private static string ParameterAt(string route, int start)
    {
        var end = route.IndexOfAny([':', '}', '='], start);
        return route[start..(end < 0 ? route.Length : end)].TrimStart('*');
    }

    private static IEnumerable<Type> ApiControllers()
        => typeof(SourcesController).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract);

    /// <summary>Усі дії змін за ідентифікатором з'єднання, сутності чи потоку в маршруті: «контролер.дія → маршрут → параметр → вид».</summary>
    public static TheoryData<string, string, string, SourceDeletionKind> Paths()
    {
        var data = new TheoryData<string, string, string, SourceDeletionKind>();
        foreach (var (action, route, parameter, kind) in SourceRoutes(ApiControllers()))
        {
            data.Add(action, route, parameter, kind);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Paths))]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public void Кожен_шлях_змін_за_id_під_сторожем_кошика(string action, string route, string parameter, SourceDeletionKind kind)
    {
        var guards = GuardOf(action, ApiControllers()).Where(a => a.Body is null).ToList();

        Assert.True(
            guards.Any(g => g.Kind == kind && string.Equals(g.Route, parameter, StringComparison.OrdinalIgnoreCase)),
            $"{action} ({route}) без [RejectTrashedSource(SourceDeletionKind.{kind}, Route = \"{parameter}\")]");
    }

    /// <summary>
    /// ✎ fx-source-delete-followups AC-2 (мутація назавжди): новий контролер будь-де, з будь-яким іменем параметра, без сторожа
    /// — скан його бачить; зі сторожем на тому самому параметрі — ні.
    /// </summary>
    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public void Новий_контролер_без_сторожа_з_будь_яким_іменем_параметра_червоний()
    {
        var unguarded = Unguarded([typeof(UnguardedFixtureController), typeof(GuardedFixtureController)]);

        Assert.Equal(3, unguarded.Count);
        Assert.Contains(unguarded, u => u.Contains("UnguardedFixtureController.Touch", StringComparison.Ordinal) && u.Contains("\"entityRef\"", StringComparison.Ordinal));
        Assert.Contains(unguarded, u => u.Contains("UnguardedFixtureController.Run", StringComparison.Ordinal) && u.Contains("\"calcSubjectId\"", StringComparison.Ordinal));
        Assert.Contains(unguarded, u => u.Contains("UnguardedFixtureController.Probe", StringComparison.Ordinal) && u.Contains("DataSource", StringComparison.Ordinal));
        Assert.DoesNotContain(unguarded, u => u.Contains("GuardedFixtureController", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Сторож_читає_параметр_маршруту_за_іменем()
    {
        var store = Substitute.For<ISourceDeletionStore>();
        store.IsTrashedAsync(SourceDeletionKind.CalcSubject, 41, Arg.Any<CancellationToken>()).Returns(true);
        var context = Context(store, HttpMethods.Post, 0);
        context.RouteData.Values["calcSubjectId"] = "41";

        await Assert.ThrowsAsync<NotFoundException>(() => new RejectTrashedSourceAttribute(SourceDeletionKind.CalcSubject) { Route = "calcSubjectId" }
            .OnActionExecutionAsync(context, () => Task.FromResult<ActionExecutedContext>(null!)));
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

    /// <summary>Чужий маршрут без сторожа: потік у параметрі з іменем, сутність під префіксом з іншим іменем, абсолютний шлях.</summary>
    [NonController]
    [Route("api/v1/reports")]
    internal sealed class UnguardedFixtureController : ControllerBase
    {
        [HttpPut("by-feed/{calcSubjectId:int}")]
        public IActionResult Run(int calcSubjectId) => Ok(calcSubjectId);

        [HttpPost("~/api/v1/sources/{entityRef:int}/touch")]
        public IActionResult Touch(int entityRef) => Ok(entityRef);

        [HttpPost("/api/v1/data-sources/{connection}/probe")]
        public IActionResult Probe(int connection) => Ok(connection);

        [HttpGet("by-feed/{calcSubjectId:int}")]
        public IActionResult Read(int calcSubjectId) => Ok(calcSubjectId);
    }

    /// <summary>Те саме зі сторожем на своєму параметрі.</summary>
    [NonController]
    [Route("api/v1/reports")]
    internal sealed class GuardedFixtureController : ControllerBase
    {
        [HttpPut("by-feed-2/{calcSubjectId:int}")]
        [RejectTrashedSource(SourceDeletionKind.CalcSubject, Route = "calcSubjectId")]
        public IActionResult Run(int calcSubjectId) => Ok(calcSubjectId);

        [HttpPost("~/api/v1/sources/{entityRef:int}/touch-2")]
        [RejectTrashedSource(SourceDeletionKind.SourceEntity, Route = "entityRef")]
        public IActionResult Touch(int entityRef) => Ok(entityRef);
    }
}
