// tests/Ecr.Api.Tests/Security/RejectTrashedSourceTests.cs
using System.Reflection;
using Ecr.Api.Controllers;
using Ecr.Api.Security;
using Ecr.Application.Errors;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.External;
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
        var guard = method.GetCustomAttribute<RejectTrashedSourceAttribute>() ?? controller.GetCustomAttribute<RejectTrashedSourceAttribute>();

        Assert.True(guard is not null, $"{action} ({route}) без [RejectTrashedSource]");
        Assert.Equal(kind, guard!.Kind);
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

    private static ActionExecutingContext Context(ISourceDeletionStore store, string method, int id)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(store).BuildServiceProvider(),
        };
        http.Request.Method = method;
        var route = new RouteData();
        route.Values["id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new ActionExecutingContext(
            new ActionContext(http, route, new ActionDescriptor()), [], new Dictionary<string, object?>(), controller: new object());
    }
}
