using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Registries.Flert;
using Ecr.Application.Registries.Rules;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A month calculated with a gas composition that does not add up to 100 %.</summary>
public sealed partial class PendingChangeNumberTests
{
    private const decimal WrongShare = 95m;

    /// <summary>
    /// The number is calculated and shown, and the document says once, whatever the number of its rows, which composition was wrong. Who may
    /// not see the compositions gets no name. After the correction and the next calculation there is nothing to say.
    /// </summary>
    [Fact]
    public async Task Document_names_the_wrong_composition_it_was_calculated_with_until_it_is_right()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 2);
        await using var db = Context();
        var (_, column) = await FirstCellAsync(db, doc, doc.ColumnDefIds[1]);
        db.CellValues.Add(new CellValue(
            new CellAddress(January, doc.RowIds[1], doc.ColumnDefIds[1]), doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
        await db.SaveChangesAsync();

        // The page does not change a composition that an approved calculation has used: the other cases of this class approved one.
        await db.ApprovalStates.ExecuteDeleteAsync();
        await db.CalculationRuns.Where(r => r.Status == CalculationRun.CurrentStatus)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, CalculationRun.SupersededStatus));
        var (stream, version) = await WrongCompositionAsync(db, await NewUserAsync(db, doc.ProjectId));
        await SumIsCheckedAsync(db);

        var registries = await db.RegistryDefs.AsNoTracking()
            .Where(r => r.SystemRole == FlertCompositionSchema.StreamRole || r.SystemRole == FlertCompositionSchema.CaseRole
                        || r.SystemRole == FlertCompositionSchema.CompositionRole)
            .Select(r => r.Id).ToArrayAsync();
        Assert.Equal(3, registries.Length);

        // Two rows of 5 × 95 % each.
        var world = await FinishAsync(
            doc, Middle.Methodology, _ => string.Empty,
            $"row.{column} * REGSUM(\"GAS_COMPOSITION\", ROW.CASE == REGFIND(\"STREAM_CASE\", REGFIND(\"STREAM\", \"{stream}\"), \"Case A\"), ROW.MOL_PCT) / 100",
            9.5m, registries);

        using var app = WorkingHost(world.Kind);
        using var client = await SignInAsync(app, world.UserName);
        var found = Assert.Single(await CompositionsAsync(client, world));
        Assert.Equal(WrongShare, decimal.Parse(found.GetProperty("sum").GetString()!, CultureInfo.InvariantCulture));
        Assert.Equal("Case A", found.GetProperty("caseName").GetString());
        Assert.StartsWith("Test stream", found.GetProperty("streamName").GetString(), StringComparison.Ordinal);
        Assert.Equal(PeriodKeyValue, found.GetProperty("periodKey").GetInt32());

        using (var stranger = await SignInAsync(app, await NewUserAsync(db, doc.ProjectId, "Document.View")))
        {
            var unnamed = Assert.Single(await CompositionsAsync(stranger, world));
            Assert.Equal(WrongShare, decimal.Parse(unnamed.GetProperty("sum").GetString()!, CultureInfo.InvariantCulture));
            Assert.DoesNotContain("Case A", unnamed.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("Test stream", unnamed.GetRawText(), StringComparison.Ordinal);
        }

        await GasAsync(app, client.PutAsJsonAsync(Gas($"versions/{version}"), Composition(100m)));
        await DispatchAsync(app, db);
        await SettledAsync(db);
        await RecalculateAsync(app, world);
        await SettledAsync(db);

        Assert.Equal(10m, await NumberAsync(db, world));
        Assert.Empty(await CompositionsAsync(client, world));
    }

    /// <summary>A stream with one version whose only component has 95 %.</summary>
    private async Task<(string StreamCode, long Version)> WrongCompositionAsync(EcrDbContext db, string editorName)
    {
        using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
        using var editor = await SignInAsync(app, editorName);
        var created = await GasAsync(app, editor.PostAsJsonAsync(Gas("streams"), new
        {
            name = $"Test stream {Guid.NewGuid():N}"[..30], number = "T-1", isOnshore = true, isSour = false, isHmb = false,
            hmbDoc = (string?)null, group = 1, hidden = false,
        }));
        var id = created.GetProperty("stream").GetProperty("id").GetInt64();
        var added = await GasAsync(app, editor.PostAsJsonAsync(Gas($"streams/{id}/versions"), Composition(WrongShare)));
        return (
            await db.RegistryEntries.Where(e => e.Id == id).Select(e => e.Code).SingleAsync(),
            added.GetProperty("stream").GetProperty("cases")[0].GetProperty("versions")[0].GetProperty("id").GetInt64());
    }

    private static object Composition(decimal methane) => new
    {
        caseName = "Case A",
        validFrom = "2026-01-01",
        temperatureC = 20m,
        densityOp = 0.8m,
        mwHysys = (decimal?)null,
        z = (decimal?)null,
        components = new[] { new { code = "Methane", molPct = methane } },
    };

    /// <summary>The registry of cases compares the sum of the components with 100 %, half a percent is allowed.</summary>
    private static async Task SumIsCheckedAsync(EcrDbContext db)
    {
        var caseId = await db.RegistryDefs.Where(d => d.SystemRole == FlertCompositionSchema.CaseRole).Select(d => d.Id).SingleAsync();
        var composition = await db.RegistryDefs
            .Where(d => d.SystemRole == FlertCompositionSchema.CompositionRole).Select(d => d.Code).SingleAsync();
        var parameters = $$"""{"template":"childSum","child":"{{composition}}","field":"MOL_PCT","target":100,"tolerance":0.5}""";
        var rule = await db.RegistryRuleDefs.SingleOrDefaultAsync(r => r.RegistryDefId == caseId && r.Code == FlertCompositionSchema.Sum100Rule);
        if (rule is null)
        {
            rule = new RegistryRuleDef(
                caseId, EcrCode.Create(FlertCompositionSchema.Sum100Rule), RegistryRuleKind.Expression,
                RegistryRuleTemplates.ChildSumExpression(
                    composition, FlertCompositionSchema.RowCase, FlertCompositionSchema.RowMolPct, 100m, 0.5m),
                ValidationSeverity.Warning, Name("The sum is not 100 %"), parameters);
            db.RegistryRuleDefs.Add(rule);
        }

        rule.SetParameters(parameters);
        rule.SetActive(true);
        await db.SaveChangesAsync();
    }

    /// <summary>What the Issues of the document say about compositions.</summary>
    private static async Task<IReadOnlyList<JsonElement>> CompositionsAsync(HttpClient client, World w)
    {
        var answer = JsonDocument.Parse(await client.GetStringAsync(new Uri(
            $"/api/v1/documents/{w.Doc.DocumentId}/calculation-issues?periodKey={PeriodKeyValue}", UriKind.Relative))).RootElement;
        return answer.TryGetProperty("compositions", out var found) && found.ValueKind == JsonValueKind.Array ? [.. found.EnumerateArray()] : [];
    }
}
