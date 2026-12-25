// tests/Ecr.Api.Tests/GasCompositionSweepScopeApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A change of the gas composition on its page puts the run over the calculations with the scope of that very change: the
/// reference lists of the cases and of the composition, and the months the change touches - not a run over everything.
/// </summary>
/// <remarks>
/// That the run keeps to the scope it is given is proven by <c>CalcSubjectCompositionSqlTests</c>, which puts the scope together by
/// hand; here the scope comes from <c>GasCompositionService</c>, through HTTP.
/// <para>
/// Mutations in <c>GasCompositionService.EnqueueAsync</c>: (1) <c>null</c> as the payload instead of <c>scope</c> - both tests are red;
/// (2) <c>PeriodKey(affected?.From)</c> becomes <c>null</c> - both red; (3) <c>PeriodKey(affected?.To)</c> becomes <c>null</c> - the test
/// of the version inside the history is red.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class GasCompositionSweepScopeApiTests(SqlServerFixture sql)
{
    private const string Password = "Gas-Sweep-Scope-Api-2026!";

    private static readonly int[] TakenOver = [205103, 205104, 205105, 205106];

    private static readonly int[] LeftAlone = [205012, 205101, 205102, 205108, 205201];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task First_version_gives_the_run_its_lists_and_all_months_from_its_start()
    {
        var jobs = Jobs();
        using var app = App(jobs);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);
        var streamEntryId = await CreateStreamAsync(editor, app);
        jobs.ClearReceivedCalls();

        await AddVersionAsync(editor, app, streamEntryId, "2051-02-01", 97m);

        var scope = SingleScope(jobs);
        Assert.Equal(await RegistryIdsAsync(app), scope.RegistryIds.Order().ToList());
        Assert.Equal(((int?)205102, (int?)null), (scope.FromPeriod, scope.ToPeriod));

        await OkAsync(await editor.DeleteAsync(Url($"streams/{streamEntryId}")), app);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Version_inside_the_history_gives_the_run_only_the_months_it_takes_over()
    {
        var jobs = Jobs();
        using var app = App(jobs);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);
        var streamEntryId = await CreateStreamAsync(editor, app);
        await AddVersionAsync(editor, app, streamEntryId, "2051-01-01", 97m);
        await AddVersionAsync(editor, app, streamEntryId, "2051-07-01", 96m);
        jobs.ClearReceivedCalls();

        // It takes March to June over from the first version; the months before March and after July keep their composition.
        await AddVersionAsync(editor, app, streamEntryId, "2051-03-01", 95m);

        var scope = SingleScope(jobs);
        Assert.Equal(await RegistryIdsAsync(app), scope.RegistryIds.Order().ToList());
        Assert.All(TakenOver, month => Assert.True(scope.Contains(month), $"{month} is left out: {scope.TargetKey()}"));
        Assert.All(LeftAlone, month => Assert.False(scope.Contains(month), $"{month} is in: {scope.TargetKey()}"));

        await OkAsync(await editor.DeleteAsync(Url($"streams/{streamEntryId}")), app);
    }

    /// <summary>The scope of the only run the change put; a run over everything has no scope at all.</summary>
    private static CalcSubjectSweepScope SingleScope(IBackgroundJobScheduler jobs)
    {
        var call = Assert.Single(jobs.ReceivedCalls(), c =>
            c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync)
            && c.GetMethodInfo().GetGenericArguments()[0] == typeof(ICalcSubjectCompositionJob));
        return Assert.IsType<CalcSubjectSweepScope>(call.GetArguments()[1]);
    }

    /// <summary>The lists of the cases and of the composition, in the order of their identifiers.</summary>
    private static async Task<List<int>> RegistryIdsAsync(EcrApiFactory app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var lists = await scope.ServiceProvider.GetRequiredService<IGasCompositionStore>().FindRegistriesAsync(CancellationToken.None);
        Assert.NotNull(lists);
        return new List<int> { lists.Case, lists.Composition }.Order().ToList();
    }

    private static IBackgroundJobScheduler Jobs()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.IsValidCron(Arg.Any<string>(), out _).ReturnsForAnyArgs(true);
        return jobs;
    }

    private EcrApiFactory App(IBackgroundJobScheduler jobs)
        => new(sql) { ExtraServices = services => services.AddScoped(_ => jobs) };

    private static async Task AddVersionAsync(HttpClient editor, EcrApiFactory app, long streamEntryId, string from, decimal methane)
        => await OkAsync(
            await editor.PostAsJsonAsync(
                Url($"streams/{streamEntryId}/versions"),
                Version("Sweep scope case", from, ("Methane", methane), ("Ethane", 100m - methane))),
            app);

    private static async Task<long> CreateStreamAsync(HttpClient editor, EcrApiFactory app)
    {
        var name = $"Sweep scope {Guid.NewGuid():N}"[..30];
        var created = await OkAsync(await editor.PostAsJsonAsync(Url("streams"), Stream(name)), app);
        return created.GetProperty("stream").GetProperty("id").GetInt64();
    }

    private static Uri Url(string path) => new($"/api/v1/gas-composition/{path}", UriKind.Relative);

    private static object Stream(string name)
        => new { name, number = "T-1", isOnshore = true, isSour = false, isHmb = false, hmbDoc = (string?)null, group = 1, hidden = false };

    private static object Version(string caseName, string from, params (string Code, decimal Value)[] components)
        => new
        {
            caseName,
            validFrom = from,
            temperatureC = 20m,
            densityOp = (decimal?)null,
            mwHysys = (decimal?)null,
            z = (decimal?)null,
            components = components.Select(c => new { code = c.Code, molPct = c.Value }),
            acceptSumDeviation = false,
        };

    private static async Task<JsonElement> OkAsync(HttpResponseMessage response, EcrApiFactory app)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text} | {app.ErrorsText}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, string[] permissions)
    {
        var name = $"gsw_{Guid.NewGuid():N}"[..20];
        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync();
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Gas sweep scope test" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync();
        }

        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
