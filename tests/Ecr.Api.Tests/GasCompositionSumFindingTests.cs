// tests/Ecr.Api.Tests/GasCompositionSumFindingTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Registries.Flert;
using Ecr.Application.Registries.Rules;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Components of a gas composition that do not add up to 100 % are a finding, never a refusal, and the allowed deviation is data: the
/// parameter <c>tolerance</c> of the rule that adds up the components, on the registry of cases.
/// </summary>
/// <remarks>
/// The database is shared by the collection: a test works with a stream of its own and puts the rule back as it was.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class GasCompositionSumFindingTests(SqlServerFixture sql)
{
    private const string Password = "Gas-Composition-Sum-2026!";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task A_sum_off_100_is_saved_without_a_question_and_marked()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app);
        var stream = await NewStreamAsync(editor, app);

        await WithToleranceAsync(0.5m, isActive: true, async () =>
        {
            var saved = await SaveAsync(editor, app, stream, 95m);
            Assert.Equal(95m, Dec(saved.GetProperty("sum")));
            Assert.False(saved.GetProperty("noComposition").GetBoolean());

            Assert.Equal((1, 0), await MarksAsync(editor, app, stream));

            // The same for a change of a version that exists.
            var changed = await OkAsync(
                await editor.PutAsJsonAsync(Url($"versions/{saved.GetProperty("id").GetInt64()}"), Body(94m)), app);
            Assert.Equal(94m, Dec(OnlyVersion(changed).GetProperty("sum")));
        });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task An_empty_composition_is_saved_with_its_own_mark()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app);
        var stream = await NewStreamAsync(editor, app);

        await WithToleranceAsync(0.5m, isActive: true, async () =>
        {
            var saved = await SaveAsync(editor, app, stream, methane: null);

            Assert.True(saved.GetProperty("noComposition").GetBoolean());
            Assert.Equal((1, 1), await MarksAsync(editor, app, stream));
        });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-195")]
    public async Task The_allowed_deviation_is_the_one_of_the_rule()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app);
        var stream = await NewStreamAsync(editor, app);
        await SaveAsync(editor, app, stream, 99.7m);

        // The bound itself still passes; a smaller one makes the same version a finding.
        await WithToleranceAsync(0.3m, isActive: true, async () =>
            Assert.Equal((0, 0), await MarksAsync(editor, app, stream)));
        await WithToleranceAsync(0.2m, isActive: true, async () =>
        {
            Assert.Equal((1, 0), await MarksAsync(editor, app, stream));
            var check = (await ListAsync(editor, app)).GetProperty("sumCheck");
            Assert.Equal(0.2m, Dec(check.GetProperty("tolerance")));
            Assert.Equal(FlertCompositionSchema.Sum100Rule, check.GetProperty("ruleCode").GetString());
        });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-195")]
    public async Task Without_an_active_rule_the_sum_is_not_compared_and_the_answer_says_so()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app);
        var stream = await NewStreamAsync(editor, app);

        await WithToleranceAsync(0.5m, isActive: false, async () =>
        {
            await SaveAsync(editor, app, stream, 95m);

            Assert.Equal((0, 0), await MarksAsync(editor, app, stream));
            var check = (await ListAsync(editor, app)).GetProperty("sumCheck");
            Assert.Equal(JsonValueKind.Null, check.GetProperty("tolerance").ValueKind);
            Assert.False(string.IsNullOrEmpty(check.GetProperty("registryCode").GetString()));
        });
    }

    /// <summary>
    /// The sum below which a composition is probably incomplete is set in the same rule. A rule that names none keeps 90, so nothing changes until somebody
    /// sets it.
    /// </summary>
    /// <remarks>Mutation: the limit is a number of the code - red with 95 and with 80.</remarks>
    [Theory]
    [InlineData(null, 85, 1)]
    [InlineData(null, 90, 0)]
    [InlineData(95, 93, 1)]
    [InlineData(80, 85, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-195")]
    public async Task The_limit_of_an_incomplete_sum_is_the_one_of_the_rule(int? limit, int methane, int expected)
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app);
        var stream = await NewStreamAsync(editor, app);
        await SaveAsync(editor, app, stream, methane);

        await WithToleranceAsync(0.5m, isActive: true, limit: limit, body: async () =>
        {
            var list = await ListAsync(editor, app);
            var row = Assert.Single(list.GetProperty("streams").EnumerateArray().ToList(), s => s.GetProperty("id").GetInt64() == stream);
            Assert.Equal((1, expected), (row.GetProperty("deviatingVersions").GetInt32(), row.GetProperty("lowSumVersions").GetInt32()));
            Assert.True(
                list.GetProperty("sumCheck").TryGetProperty("lowSumBelow", out var told) && Dec(told) == (limit ?? 90),
                $"the page is told the limit in force: {list.GetProperty("sumCheck")}");
        });
    }

    /// <summary>The description of a registry says of which sum the limit is read: the form shows it nowhere else.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-195")]
    public async Task The_registry_says_of_which_sum_the_limit_of_an_incomplete_sum_is_read()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app);
        await NewStreamAsync(editor, app); // The first stream makes the registries: alone in a new database there are none.
        string cases, composition;
        await using (var db = Context())
        {
            cases = await db.RegistryDefs.Where(d => d.SystemRole == FlertCompositionSchema.CaseRole).Select(d => d.Code).SingleAsync();
            composition = await db.RegistryDefs.Where(d => d.SystemRole == FlertCompositionSchema.CompositionRole).Select(d => d.Code).SingleAsync();
        }

        var ofCases = await DefinitionAsync(cases);
        Assert.True(ofCases.TryGetProperty("incompleteSum", out var sum), "the description does not say it");
        Assert.Equal(
            (composition, FlertCompositionSchema.RowMolPct, 100m),
            (sum.GetProperty("child").GetString(), sum.GetProperty("field").GetString(), Dec(sum.GetProperty("target"))));
        Assert.Equal(JsonValueKind.Null, (await DefinitionAsync(composition)).GetProperty("incompleteSum").ValueKind);

        async Task<JsonElement> DefinitionAsync(string code)
            => await OkAsync(await editor.GetAsync(new Uri($"/api/v1/registries/{code}/definition", UriKind.Relative)), app);
    }

    /// <summary>Runs the body with the given tolerance in the rule of the case registry and puts the rule back.</summary>
    private async Task WithToleranceAsync(decimal tolerance, bool isActive, Func<Task> body, int? limit = null)
    {
        int caseId;
        (string? Parameters, bool IsActive)? before;
        await using (var db = Context())
        {
            caseId = await db.RegistryDefs.Where(d => d.SystemRole == FlertCompositionSchema.CaseRole).Select(d => d.Id).SingleAsync();
            var composition = await db.RegistryDefs
                .Where(d => d.SystemRole == FlertCompositionSchema.CompositionRole).Select(d => d.Code).SingleAsync();
            var parameters = string.Create(
                CultureInfo.InvariantCulture,
                $$"""{"template":"childSum","child":"{{composition}}","field":"MOL_PCT","target":100,"tolerance":{{tolerance}}{{(limit is null ? string.Empty : $",\"incompleteBelow\":{limit}")}}}""");
            var rule = await RuleAsync(db, caseId);
            before = rule is null ? null : (rule.ParametersJson, rule.IsActive);
            if (rule is null)
            {
                rule = new RegistryRuleDef(
                    caseId, EcrCode.Create(FlertCompositionSchema.Sum100Rule), RegistryRuleKind.Expression,
                    RegistryRuleTemplates.ChildSumExpression(
                        composition, FlertCompositionSchema.RowCase, FlertCompositionSchema.RowMolPct, 100m, tolerance),
                    ValidationSeverity.Warning, Text("The sum is not 100 %"), parameters);
                db.RegistryRuleDefs.Add(rule);
            }

            rule.SetParameters(parameters);
            rule.SetActive(isActive);
            await db.SaveChangesAsync();
        }

        try
        {
            await body();
        }
        finally
        {
            await using var db = Context();
            var rule = (await RuleAsync(db, caseId))!;
            if (before is { } old)
            {
                rule.SetParameters(old.Parameters);
                rule.SetActive(old.IsActive);
            }
            else
            {
                db.RegistryRuleDefs.Remove(rule);
            }

            await db.SaveChangesAsync();
        }
    }

    private static Task<RegistryRuleDef?> RuleAsync(EcrDbContext db, int caseId)
        => db.RegistryRuleDefs.SingleOrDefaultAsync(r => r.RegistryDefId == caseId && r.Code == FlertCompositionSchema.Sum100Rule);

    private static async Task<long> NewStreamAsync(HttpClient editor, EcrApiFactory app)
    {
        var created = await OkAsync(
            await editor.PostAsJsonAsync(Url("streams"), new
            {
                name = $"Sum {Guid.NewGuid():N}"[..24],
                number = "S-1",
                isOnshore = true,
                isSour = false,
                isHmb = false,
                hmbDoc = (string?)null,
                group = 1,
                hidden = false,
            }),
            app);
        return created.GetProperty("stream").GetProperty("id").GetInt64();
    }

    /// <summary>A new case with one version; <c>null</c> - without components.</summary>
    private static async Task<JsonElement> SaveAsync(HttpClient editor, EcrApiFactory app, long stream, decimal? methane)
        => OnlyVersion(await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{stream}/versions"), Body(methane)), app));

    /// <summary>No confirmation is sent: nothing asks for one. A change of a version ignores the name of the case.</summary>
    private static object Body(decimal? methane) => new
    {
        caseName = "Case A",
        validFrom = "2026-01-01",
        temperatureC = 20m,
        densityOp = (decimal?)null,
        mwHysys = (decimal?)null,
        z = (decimal?)null,
        components = methane is { } value ? new[] { new { code = "Methane", molPct = value } } : [],
    };

    private static JsonElement OnlyVersion(JsonElement result)
        => Assert.Single(
            Assert.Single(result.GetProperty("stream").GetProperty("cases").EnumerateArray().ToList())
                .GetProperty("versions").EnumerateArray().ToList());

    /// <summary>Marks of the stream in the list: versions off 100 %, and those without a composition among them.</summary>
    private static async Task<(int Deviating, int Empty)> MarksAsync(HttpClient editor, EcrApiFactory app, long stream)
    {
        var row = (await ListAsync(editor, app)).GetProperty("streams").EnumerateArray().Single(s => s.GetProperty("id").GetInt64() == stream);
        return (row.GetProperty("deviatingVersions").GetInt32(), row.GetProperty("noCompositionVersions").GetInt32());
    }

    private static async Task<JsonElement> ListAsync(HttpClient editor, EcrApiFactory app)
        => await OkAsync(await editor.GetAsync(Url("streams")), app);

    /// <summary>A <c>decimal</c> travels as a string.</summary>
    private static decimal Dec(JsonElement value)
        => value.ValueKind == JsonValueKind.String ? decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetDecimal();

    private static Uri Url(string path) => new($"/api/v1/gas-composition/{path}", UriKind.Relative);

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static async Task<JsonElement> OkAsync(HttpResponseMessage response, EcrApiFactory app)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text} | {app.ErrorsText}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    /// <param name="app">Host.</param>
    /// <param name="calculations">Also the right to see calculations.</param>
    /// <param name="compositions">The rights of a person who manages gas compositions.</param>
    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, bool calculations = false, bool compositions = true)
    {
        var name = $"gsum_{Guid.NewGuid():N}"[..20];
        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), Text("Gas composition sum test"));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            string[] rights =
            [
                .. compositions ? new[] { "GasComposition.View", "GasComposition.Edit", "Registry.View" } : [],
                .. calculations ? new[] { "Calculation.View" } : [],
            ];
            db.RolePermissions.AddRange(rights.Select(right => new RolePermission(role.Id, right)));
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
