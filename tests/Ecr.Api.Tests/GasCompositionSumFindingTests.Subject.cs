// tests/Ecr.Api.Tests/GasCompositionSumFindingTests.Subject.cs
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Flert;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A calculation without a document that used a gas composition whose components do not add up to 100 %.</summary>
public sealed partial class GasCompositionSumFindingTests
{
    private const int SubjectMonth = 202603;

    /// <summary>
    /// The number is calculated and shown, and the list of months says which composition was wrong. Who may not see the compositions gets
    /// the sum without a name. A run that fails later leaves the numbers, so it leaves the finding too. After the correction and the
    /// next calculation there is nothing to say.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task A_calculation_without_a_document_names_the_wrong_composition_it_used_until_it_is_right()
    {
        var source = new OneRowSource();
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services =>
            {
                services.RemoveAll<IExternalTableSource>();
                services.AddSingleton<IExternalTableSource>(source);
            },
        };
        using var reader = await SignedInAsync(app, calculations: true);
        var stream = await NewStreamAsync(reader, app);

        await WithToleranceAsync(0.5m, isActive: true, async () =>
        {
            var version = (await SaveAsync(reader, app, stream, 97m)).GetProperty("id").GetInt64();
            var subject = await SubjectReadingAsync(stream);

            await RunSubjectAsync(app, subject);
            Assert.Equal(9.7m, await SubjectNumberAsync(subject));
            var found = Assert.Single(await WrongCompositionsAsync(reader, app, subject));
            Assert.Equal(97m, Dec(found.GetProperty("sum")));
            Assert.Equal("Case A", found.GetProperty("caseName").GetString());
            Assert.StartsWith("Sum ", found.GetProperty("streamName").GetString(), StringComparison.Ordinal);

            using (var stranger = await SignedInAsync(app, calculations: true, compositions: false))
            {
                var unnamed = Assert.Single(await WrongCompositionsAsync(stranger, app, subject));
                Assert.Equal(97m, Dec(unnamed.GetProperty("sum")));
                Assert.DoesNotContain("Case A", unnamed.GetRawText(), StringComparison.Ordinal);
                Assert.DoesNotContain("Sum ", unnamed.GetRawText(), StringComparison.Ordinal);
            }

            source.Fail = true;
            await Assert.ThrowsAnyAsync<Exception>(() => RunSubjectAsync(app, subject));
            Assert.Single(await WrongCompositionsAsync(reader, app, subject));
            source.Fail = false;

            await OkAsync(await reader.PutAsJsonAsync(Url($"versions/{version}"), Body(100m)), app);
            await RunSubjectAsync(app, subject);
            Assert.Equal(10m, await SubjectNumberAsync(subject));
            Assert.Empty(await WrongCompositionsAsync(reader, app, subject));
        });
    }

    /// <summary>What the list of months says about the compositions of the month.</summary>
    private static async Task<IReadOnlyList<JsonElement>> WrongCompositionsAsync(HttpClient client, EcrApiFactory app, int subject)
    {
        var months = await OkAsync(
            await client.GetAsync(new Uri($"/api/v1/calc-subjects/{subject}/periods", UriKind.Relative)), app);
        var month = Assert.Single(months.EnumerateArray().ToList());
        Assert.Equal(SubjectMonth, month.GetProperty("periodKey").GetInt32());
        return month.TryGetProperty("compositions", out var found) && found.ValueKind == JsonValueKind.Array
            ? [.. found.EnumerateArray()]
            : [];
    }

    private static async Task RunSubjectAsync(EcrApiFactory app, int subject)
    {
        await using var scope = app.Services.CreateAsyncScope();
        _ = await scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>().RunAsync(subject, SubjectMonth, userId: null, default);
    }

    private async Task<decimal?> SubjectNumberAsync(int subject)
    {
        await using var db = Context();
        return await (
                from result in db.CalculationResults
                join run in db.CalculationRuns on result.CalculationRunId equals run.Id
                where run.CalcSubjectId == subject && run.Status == CalculationRun.CurrentStatus && result.OutputCode == "Y"
                select result.Value)
            .SingleAsync();
    }

    /// <summary>A calculation whose methodology multiplies the source value by the share of the components of "Case A" of a stream.</summary>
    private async Task<int> SubjectReadingAsync(long stream)
    {
        await using var db = Context();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registries = await db.RegistryDefs.AsNoTracking()
            .Where(r => r.SystemRole == FlertCompositionSchema.StreamRole || r.SystemRole == FlertCompositionSchema.CaseRole
                        || r.SystemRole == FlertCompositionSchema.CompositionRole)
            .ToDictionaryAsync(r => r.SystemRole!, r => new { r.Id, r.Code });
        Assert.Equal(3, registries.Count);
        var streamCode = await db.RegistryEntries.Where(e => e.Id == stream).Select(e => e.Code).SingleAsync();
        var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

        var methodology = new Methodology(EcrCode.Create("GSS_" + tag), Text("share"));
        db.Methodologies.Add(methodology);
        var source = new DataSource(EcrCode.Create("SRC_" + tag), Text("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        var streams = registries[FlertCompositionSchema.StreamRole].Code;
        var cases = registries[FlertCompositionSchema.CaseRole].Code;
        var composition = registries[FlertCompositionSchema.CompositionRole].Code;
        var text = "rows from GAS;\n"
                   + $"var which = REGFIND(\"{cases}\", REGFIND(\"{streams}\", \"{streamCode}\"), \"Case A\");\n"
                   + $"output Y: kg = row.Volume * REGSUM(\"{composition}\", ROW.CASE == which, ROW.MOL_PCT) / 100;";
        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, DateTime.UtcNow, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(2026, 1, 1), testsPassed: true, DateTime.UtcNow);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var output = new MethodologyOutput(version.Id, EcrCode.Create("Y"), unit, 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);
        db.RegistryUses.AddRange(registries.Values.Select(r => RegistryUse.ForMethodologyFormula(version.Id, "script", r.Id, fieldPath: null)));
        var subject = new CalcSubject(
            "GAS_TEST_" + tag, "Test " + tag, source.Id,
            "SELECT Id, At, Volume FROM t WHERE At >= @PeriodStart AND At < @PeriodEnd", "Id", "At", methodology.Id, CalcSubjectGrain.Event);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();
        return subject.Id;
    }

    /// <summary>A source with one row of ten units in the month, which can be switched off.</summary>
    private sealed class OneRowSource : IExternalTableSource
    {
        public bool Fail { get; set; }

        public ExternalTransport Transport => ExternalTransport.Sql;

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => ReadTableAsync(dataSourceId, queryKey, fallbackQuery, new Dictionary<string, object?>(), maxRows, ct);

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
            => Fail
                ? throw new InvalidOperationException("source unavailable (test)")
                : Task.FromResult(new ExternalTable(
                    ["Id", "At", "Volume"], [new object?[] { "R1", new DateTime(2026, 3, 5, 10, 0, 0), 10m }], false));
    }
}
