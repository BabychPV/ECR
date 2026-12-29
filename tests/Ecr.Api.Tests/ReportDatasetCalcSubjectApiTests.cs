// tests/Ecr.Api.Tests/ReportDatasetCalcSubjectApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Джерело звітного набору «Зовнішній розрахунок» (integ-calc-pi-3) через справжній конвеєр і базу: перелік потоків
/// для вибору (<c>GET /report-datasets/calc-subjects</c>, право <c>ReportDataset.View</c>), колонки вʼюхи потоку, перевірка
/// опису проти справжнього потоку (невідомий, вимкнений) і повний цикл до <c>rpt.ds_*</c>.
/// </summary>
/// <remarks>Вʼюха потоку <c>rpt.cs_&lt;Код&gt;</c> підставна — контракт PR-2b; код потоку унікальний на тест (база спільна).</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "RDS")]
public sealed class ReportDatasetCalcSubjectApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Report-Dataset-Calc-2026!";

    private static readonly string[] Author = ["ReportDataset.View", "ReportDataset.Edit", "ReportDataset.Publish"];

    private static readonly Uri Root = new("/api/v1/report-datasets", UriKind.Relative);

    [Fact]
    public async Task Перелік_потоків_вимагає_права_і_дає_методологію_й_тип_дозволу()
    {
        var subject = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var stranger = await SignedInAsync(app, ["Document.View"]).ConfigureAwait(true);
        using var reader = await SignedInAsync(app, ["ReportDataset.View"]).ConfigureAwait(true);

        var calcSubjects = new Uri($"{Root}/calc-subjects", UriKind.Relative);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(calcSubjects).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(Columns(subject.Code)).ConfigureAwait(true)).StatusCode);

        var list = await JsonAsync(await reader.GetAsync(calcSubjects).ConfigureAwait(true)).ConfigureAwait(true);
        var item = Assert.Single(list.EnumerateArray(), e => e.GetProperty("code").GetString() == subject.Code);
        Assert.True(item.GetProperty("isActive").GetBoolean());
        Assert.Equal(subject.MethodologyCode, item.GetProperty("methodologyCode").GetString());

        var columns = await JsonAsync(await reader.GetAsync(Columns(subject.Code)).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal(($"cs_{subject.Code}", true), (columns.GetProperty("viewName").GetString(), columns.GetProperty("exists").GetBoolean()));
        Assert.Contains(columns.GetProperty("columns").EnumerateArray(), c => c.GetProperty("name").GetString() == "CO2");

        var missing = await JsonAsync(await reader.GetAsync(Columns("NO_SUCH_STREAM")).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.False(missing.GetProperty("exists").GetBoolean());
    }

    [Fact]
    public async Task Набір_над_потоком_перевіряється_публікується_і_вʼюха_віддає_рядки()
    {
        var subject = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Author).ConfigureAwait(true);
        var code = "Calc" + subject.Code[^8..];

        // Код із пробілами довкола зберігається обрізаним — інакше вʼюха набору шукала б rpt.cs_ із пробілом і не зібралась.
        var created = await JsonAsync(await client.PostAsJsonAsync(Root, Spec(code, $" {subject.Code} ")).ConfigureAwait(true)).ConfigureAwait(true);
        var datasetId = created.GetProperty("datasetId").GetInt32();
        var rowVersion = created.GetProperty("rowVersion").GetString();

        var unknown = await JsonAsync(
            await client.PostAsJsonAsync(At(datasetId, "draft/validate"), Spec(code, "NO_SUCH_STREAM")).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.False(unknown.GetProperty("canPublish").GetBoolean());
        Assert.Contains("rds.check.calcSubjectUnknown", unknown.GetRawText(), StringComparison.Ordinal);

        // Код із пробілами довкола — той самий потік; «число» над decimal(38,12) потоку — попередження, не помилка.
        var check = await JsonAsync(
            await client.PostAsJsonAsync(At(datasetId, "draft/validate"), Spec(code, $" {subject.Code} ")).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.True(check.GetProperty("canPublish").GetBoolean(), check.GetRawText());
        Assert.Contains("rds.check.numberNarrowed", check.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("rds.check.calcSubjectUnknown", check.GetRawText(), StringComparison.Ordinal);

        var published = await JsonAsync(
            await client.PostAsJsonAsync(At(datasetId, "draft/publish"), new { rowVersion, reason = "calc stream" }).ConfigureAwait(true))
            .ConfigureAwait(true);
        Assert.Equal("Created", published.GetProperty("viewAction").GetString());
        Assert.Equal(2, await ScalarAsync($"SELECT COUNT(*) FROM rpt.[ds_{code}] WHERE Emission IS NOT NULL").ConfigureAwait(true));

        // Вимкнений потік не пускає до публікації.
        await ExecuteAsync($"UPDATE calc.CalcSubject SET IsActive = 0 WHERE Code = N'{subject.Code}'").ConfigureAwait(true);
        var listed = await JsonAsync(await client.GetAsync(new Uri($"{Root}/calc-subjects", UriKind.Relative)).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.False(Assert.Single(listed.EnumerateArray(), e => e.GetProperty("code").GetString() == subject.Code).GetProperty("isActive").GetBoolean());
        var off = await JsonAsync(
            await client.PostAsJsonAsync(At(datasetId, "draft/validate"), Spec(code, subject.Code)).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Contains("rds.check.calcSubjectInactive", off.GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>F198: a shadow cannot be read, but it exists: the check says whose shadow it is and what to choose, not "does not exist".</summary>
    [Fact]
    public async Task A_shadow_is_refused_with_the_name_of_the_stream_to_choose()
    {
        var compared = await SeedAsync().ConfigureAwait(true);
        var shadow = await SeedAsync().ConfigureAwait(true);
        await ExecuteAsync($"""
            UPDATE calc.CalcSubject SET ShadowOfId = (SELECT Id FROM calc.CalcSubject WHERE Code = N'{compared.Code}') WHERE Code = N'{shadow.Code}'
            """).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Author).ConfigureAwait(true);
        var code = "Shadow" + shadow.Code[^8..];
        var created = await JsonAsync(await client.PostAsJsonAsync(Root, Spec(code, shadow.Code)).ConfigureAwait(true)).ConfigureAwait(true);
        var datasetId = created.GetProperty("datasetId").GetInt32();

        var check = (await JsonAsync(
            await client.PostAsJsonAsync(At(datasetId, "draft/validate"), Spec(code, shadow.Code)).ConfigureAwait(true)).ConfigureAwait(true)).GetRawText();
        Assert.Contains("rds.check.calcSubjectShadow", check, StringComparison.Ordinal);
        Assert.Contains(compared.Code, check, StringComparison.Ordinal);
        Assert.DoesNotContain("rds.check.calcSubjectUnknown", check, StringComparison.Ordinal);
    }

    /// <summary>H11: the stream becomes a shadow after the check and before the publication is written: refused with the stream to choose.</summary>
    [Fact]
    public async Task A_stream_marked_as_a_shadow_after_the_check_is_not_published()
    {
        var compared = await SeedAsync().ConfigureAwait(true);
        var shadow = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services =>
            {
                var registered = services.Last(d => d.ServiceType == typeof(IReportDatasetStore));
                services.Remove(registered);
                services.AddScoped(sp => BeforeThePublication.Wrap(
                    (IReportDatasetStore)ActivatorUtilities.CreateInstance(sp, registered.ImplementationType!),
                    () => ExecuteAsync($"""
                        UPDATE calc.CalcSubject SET ShadowOfId = (SELECT Id FROM calc.CalcSubject WHERE Code = N'{compared.Code}') WHERE Code = N'{shadow.Code}'
                        """)));
            },
        };
        using var client = await SignedInAsync(app, Author).ConfigureAwait(true);
        var created = await JsonAsync(
            await client.PostAsJsonAsync(Root, Spec("Late" + shadow.Code[^8..], shadow.Code)).ConfigureAwait(true)).ConfigureAwait(true);
        var datasetId = created.GetProperty("datasetId").GetInt32();
        var rowVersion = created.GetProperty("rowVersion").GetString();

        using var published = await client.PostAsJsonAsync(At(datasetId, "draft/publish"), new { rowVersion, reason = "calc stream" }).ConfigureAwait(true);
        var text = await published.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(published.StatusCode == HttpStatusCode.UnprocessableEntity, $"{published.StatusCode}: {text}");
        Assert.Contains("rds.check.calcSubjectShadow", text, StringComparison.Ordinal);
        Assert.Contains(compared.Code, text, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM cfg.ReportDatasetRevision WHERE DatasetId = {datasetId} AND PublishedAt IS NULL").ConfigureAwait(true));
    }

    private sealed record Subject(string Code, string MethodologyCode);

    private static Uri Columns(string calcSubjectCode)
        => new($"{Root}/source-columns?shape=CalcSubject&calcSubjectCode={calcSubjectCode}", UriKind.Relative);

    private static Uri At(int id, string tail)
        => new($"{Root}/{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}/{tail}", UriKind.Relative);

    private static object Spec(string code, string calcSubjectCode) => new
    {
        schema = 1,
        code,
        name = new Dictionary<string, string> { ["en"] = "Flares" },
        consumer = "SSRS",
        columns = new object[] { new { code = "Emission", kind = 1 }, new { code = "Flare", kind = 0 } },
        sources = new object[]
        {
            new
            {
                label = "stream",
                templateCode = string.Empty,
                sheetCode = string.Empty,
                tableCode = string.Empty,
                shape = 3,
                calcSubjectCode,
                map = new Dictionary<string, object>
                {
                    ["Emission"] = new { kind = 0, column = "CO2" },
                    ["Flare"] = new { kind = 0, column = "Source" },
                },
            },
        },
    };

    private async Task<Subject> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var code = "RDSCALC_" + tag;
        await using (var db = Context())
        {
            var methodology = new Methodology(EcrCode.Create("RDSM_" + tag), Name("methodology"));
            db.Methodologies.Add(methodology);
            var source = new DataSource(EcrCode.Create("RDSS_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            await db.SaveChangesAsync().ConfigureAwait(false);

            db.CalcSubjects.Add(new CalcSubject(
                code, "Stream " + tag, source.Id,
                "SELECT EFID, StartTime, Volume FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
                "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await ExecuteAsync($"""
            CREATE VIEW rpt.[cs_{code}] AS
            SELECT CAST(v.rk AS nvarchar(100)) AS [_RowKey], CAST(v.period AS int) AS [_PeriodKey], N'Approved' AS [_PeriodStatus],
                   CAST(NULL AS int) AS [_PermitId], CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode,
                   CAST(v.src AS nvarchar(4000)) AS Source, TRY_CONVERT(decimal(38, 12), v.co2) AS CO2
              FROM (VALUES (N'r1', 202601, N'F1', N'1.5'), (N'r2', 202602, N'F2', N'2.5')) AS v(rk, period, src, co2);
            """).ConfigureAwait(false);
        return new Subject(code, "RDSM_" + tag);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<int> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, IReadOnlyList<string> permissions)
    {
        var name = $"rdc_{Guid.NewGuid():N}"[..20];

        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Report dataset calc test" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName = name, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return client;
    }
}

/// <summary>The real store; the hook runs right before a draft is published, after all checks of the request.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
internal class BeforeThePublication : DispatchProxy
#pragma warning restore CA1852
{
    private IReportDatasetStore _inner = null!;
    private Func<Task> _hook = null!;

    public static IReportDatasetStore Wrap(IReportDatasetStore inner, Func<Task> hook)
    {
        var proxy = Create<IReportDatasetStore, BeforeThePublication>();
        var self = (BeforeThePublication)(object)proxy;
        self._inner = inner;
        self._hook = hook;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return targetMethod.Name == nameof(IReportDatasetStore.PublishDraftAsync)
            ? AfterHookAsync(targetMethod, args)
            : targetMethod.Invoke(_inner, args);
    }

    private async Task<ReportDatasetRevisionInfo?> AfterHookAsync(MethodInfo method, object?[]? args)
    {
        await _hook().ConfigureAwait(false);
        return await ((Task<ReportDatasetRevisionInfo?>)method.Invoke(_inner, args)!).ConfigureAwait(false);
    }
}
