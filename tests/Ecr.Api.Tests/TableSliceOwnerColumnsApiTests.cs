using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Q-17: every per-cell part of the table slice (values, manual marks, source data, error marks, colours, late-edit marks)
/// follows ONE column rule. October document of a months-in-columns table; M10 is owned by October, M11 by November. The
/// check walks the whole answer, so a part added later is covered without a new test. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Decision", "Q-17")]
public sealed class TableSliceOwnerColumnsApiTests(SqlServerFixture sql)
{
    private const string Password = "Slice-Owner-Columns-Q17!";
    private const string FlagVariable = "ECR_Collection__MonthColumnRouting";
    private const int Oct = 202610;
    private const int Nov = 202611;
    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>What a cell may be asked to do, not what is in it: the grid needs these to grey the cell out.</summary>
    private static readonly HashSet<string> AccessParts =
        new(["cellPermissions", "cellConfirmations", "styleAccess", "dependentMonths"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The parts of the answer this scenario fills for each of the two cells.</summary>
    private static readonly string[] FilledParts =
        ["calcErrors", "cellStyles", "formulaOverride", "outOfWindowCells", "sourceCells"];

    [Theory]
    [InlineData("")]
    [InlineData("/compact")]
    public async Task Per_cell_parts_of_a_masked_owner_month_are_absent(string form)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var answer = await ReadAsync(s, s.OctoberOnly, routing: true, form).ConfigureAwait(true);

        Assert.Empty(PartsNaming(answer.RootElement, s.M11));
        Assert.DoesNotContain("8800011", answer.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("reason-of-M11", answer.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(FilledParts, PartsNaming(answer.RootElement, s.M10));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/compact")]
    public async Task A_reader_of_both_months_gets_every_part(string form)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var answer = await ReadAsync(s, s.OctoberNovember, routing: true, form).ConfigureAwait(true);
        Assert.Equal(FilledParts, PartsNaming(answer.RootElement, s.M10));
        Assert.Equal(FilledParts, PartsNaming(answer.RootElement, s.M11));
        AssertMarkAndValueOfPi(answer.RootElement);
    }

    /// <summary>
    /// The mark itself and the number of PI under it: <see cref="PartsNaming"/> finds a bound cell without its mark too, as a cell that
    /// may be typed over.
    /// </summary>
    private static void AssertMarkAndValueOfPi(JsonElement answer)
    {
        foreach (var month in new[] { "10", "11" })
        {
            Assert.Contains($"reason-of-M{month}", answer.GetRawText(), StringComparison.Ordinal);
            Assert.Contains($"88000{month}", answer.GetRawText(), StringComparison.Ordinal);
        }
    }

    /// <summary>A cell of October waits for a November cell: the mark stays, its source is named only to a reader of November.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_source_of_a_waiting_cell_follows_the_month_of_its_column(bool november)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var waiting = await AddWaitingCellAsync(s).ConfigureAwait(true);
        using var answer = await ReadAsync(s, november ? s.OctoberNovember : s.OctoberOnly, routing: true, string.Empty).ConfigureAwait(true);

        var mark = answer.RootElement.GetProperty("calcErrors").GetProperty($"{waiting}:{s.M10}");
        Assert.Equal(FormulaError.BlockedKind, mark.GetProperty("kind").GetString());
        Assert.Equal(november, mark.GetRawText().Contains(s.M11, StringComparison.Ordinal));
    }

    /// <summary>A month column of row 2 is not updated because of row 1 in the month of the source; returns the key of row 2.</summary>
    private async Task<string> AddWaitingCellAsync(Scenario s, int month = 10, int sourceMonth = 11)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var ids = s.Doc.RowIds;
        var keys = await db.TableRows.AsNoTracking().Where(r => r.PeriodKeyValue == Oct && (r.Id == ids[0] || r.Id == ids[1]))
            .ToDictionaryAsync(r => r.Id, r => r.RowKeyValue).ConfigureAwait(false);
        var formula = await db.FormulaDefs.AsNoTracking().Where(f => f.TableDefId == s.Doc.TableDefId).Select(f => f.Id).FirstAsync().ConfigureAwait(false);
        db.FormulaErrors.Add(new FormulaError(
            s.Doc.DocumentId, Oct, s.Doc.TableInstanceId, s.Doc.TableDefId, null, ids[1], keys[ids[1]], s.Doc.MonthColumnDefIds[month - 1], formula,
            FormulaError.BlockedKind, "DIV0", null, (2026 * 100) + sourceMonth, s.Doc.TableDefId, keys[ids[0]],
            s.Doc.MonthColumnDefIds[sourceMonth - 1], Now));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return keys[ids[1]];
    }

    /// <summary>The months of the sources are asked in one statement: a source in another month costs one command, ten months too.</summary>
    [Fact]
    public async Task Sources_of_waiting_cells_cost_one_command_for_any_number_of_months()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var reader = await UserAsync(new TestDocumentBuilder(sql.ConnectionString), s.Doc, 202601, 202612).ConfigureAwait(true);
        Environment.SetEnvironmentVariable(FlagVariable, "true");
        try
        {
            using var app = new EcrApiFactory(sql, revisionWindow: RequestCommands.TemplateWindow);
            using var client = app.CreateClient();
            using (var login = await client.PostAsJsonAsync(
                       new Uri("/api/v1/login/local", UriKind.Relative), new { userName = reader, password = Password }).ConfigureAwait(true))
            {
                Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
            }

            async Task<(int Commands, int Waiting)> CountAsync()
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(
                    $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}", UriKind.Relative));
                var (commands, body) = await RequestCommands.OfAsync(client, request, HttpStatusCode.OK, () => app.ErrorsText).ConfigureAwait(false);
                using (body)
                {
                    return (commands.Total, body.RootElement.GetProperty("calcErrors").EnumerateObject()
                        .Count(e => e.Value.GetProperty("kind").GetString() == FormulaError.BlockedKind));
                }
            }

            _ = await CountAsync().ConfigureAwait(true);
            var none = await CountAsync().ConfigureAwait(true);
            _ = await AddWaitingCellAsync(s).ConfigureAwait(true);
            var one = await CountAsync().ConfigureAwait(true);
            for (var month = 1; month <= 9; month++)
            {
                _ = await AddWaitingCellAsync(s, month, month).ConfigureAwait(true);
            }

            var ten = await CountAsync().ConfigureAwait(true);

            Assert.Equal((0, 1, 10), (none.Waiting, one.Waiting, ten.Waiting));
            Assert.True(
                one.Commands <= none.Commands + 1 && ten.Commands <= none.Commands + 1,
                $"SQL commands: no source {none.Commands}, one month {one.Commands}, ten months {ten.Commands}.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }
    }

    [Fact]
    public async Task Without_routing_the_answer_is_unchanged()
    {
        var s = await ArrangeAsync(routing: false).ConfigureAwait(true);
        using var answer = await ReadAsync(s, s.OctoberOnly, routing: false, string.Empty).ConfigureAwait(true);
        Assert.Equal(FilledParts, PartsNaming(answer.RootElement, s.M10));
        Assert.Equal(FilledParts, PartsNaming(answer.RootElement, s.M11));
        AssertMarkAndValueOfPi(answer.RootElement);
    }

    /// <summary>The counter and the steps of a long table are made with the same mask as the slice's manual cells.</summary>
    [Fact]
    public async Task Manual_cells_of_a_long_table_follow_the_same_rule()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var masked = await ReadAsync(s, s.OctoberOnly, routing: true, "/manual-cells?step=-1").ConfigureAwait(true);
        Assert.Equal(1, masked.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(s.M10, masked.RootElement.GetProperty("cell").GetProperty("columnCode").GetString());

        using var full = await ReadAsync(s, s.OctoberNovember, routing: true, "/manual-cells?step=-1").ConfigureAwait(true);
        Assert.Equal(2, full.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(s.M11, full.RootElement.GetProperty("cell").GetProperty("columnCode").GetString());
    }

    /// <summary>Top parts of the slice with an address <c>rowKey:columnCode</c> of the column (a key or a list item), at any depth.</summary>
    private static List<string> PartsNaming(JsonElement answer, string code)
    {
        var slice = answer.TryGetProperty("slice", out var inner) ? inner : answer;
        return [.. slice.EnumerateObject()
            .Where(p => !AccessParts.Contains(p.Name) && Names(p.Value, ':' + code))
            .Select(p => p.Name)
            .Order(StringComparer.Ordinal)];
    }

    private static bool Names(JsonElement node, string suffix) => node.ValueKind switch
    {
        JsonValueKind.Object => node.EnumerateObject().Any(p => p.Name.EndsWith(suffix, StringComparison.Ordinal) || Names(p.Value, suffix)),
        JsonValueKind.Array => node.EnumerateArray().Any(item => Names(item, suffix)),
        JsonValueKind.String => node.GetString()!.EndsWith(suffix, StringComparison.Ordinal),
        _ => false,
    };

    private async Task<JsonDocument> ReadAsync(Scenario s, string user, bool routing, string form)
    {
        Environment.SetEnvironmentVariable(FlagVariable, routing ? "true" : null);
        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = app.CreateClient();
            using (var login = await client.PostAsJsonAsync(
                       new Uri("/api/v1/login/local", UriKind.Relative), new { userName = user, password = Password }).ConfigureAwait(false))
            {
                Assert.True(login.IsSuccessStatusCode, $"{user}: {login.StatusCode}: {app.ErrorsText}");
            }

            using var response = await client.GetAsync(new Uri(
                $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}{form}", UriKind.Relative)).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
            return JsonDocument.Parse(body);
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }
    }

    private sealed record Scenario(TestDocument Doc, string M10, string M11, string OctoberOnly, string OctoberNovember);

    /// <summary>Row 1, columns M10 and M11: a manual value over a PI binding, the PI value, an error mark, a colour, a late edit.</summary>
    /// <param name="routing">
    /// The mark and the value of PI of M11 lie in November, where typing over and the load put them; without routing both are October's.
    /// </param>
    private async Task<Scenario> ArrangeAsync(bool routing = true)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Oct, columnCount: 2, rowCount: 2, rowMode: TableRowMode.Mixed,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        for (var m = 1; m <= 12; m++)
        {
            var key = (2026 * 100) + m;
            var period = key == Oct
                ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Oct).ConfigureAwait(false)
                : db.Periods.Add(new Period(
                    doc.ProjectId, new PeriodKey(key), (byte)m,
                    new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)))).Entity;
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        var november = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov)).ConfigureAwait(false);

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var source = new DataSource(EcrCode.Create($"SOC{tag}"), Name("Owner columns"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var entity = new SourceEntity(source.Id, $"Owner{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, "1 + 1", ExpressionDialect.Template);
        formula.AssignColumn(doc.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var author = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        var rowId = doc.RowIds[0];
        var rowKey = await db.TableRows.Where(r => r.PeriodKeyValue == Oct && r.Id == rowId).Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        var codes = new Dictionary<int, string>();
        foreach (var month in new[] { 10, 11 })
        {
            var columnId = doc.MonthColumnDefIds[month - 1];
            codes[month] = await db.ColumnDefs.Where(c => c.Id == columnId).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
            var address = new CellAddress(new PeriodKey(Oct), rowId, columnId);

            var map = EntityFieldMap.ToColumn(entity.Id, $"Field_{month}_{tag}", columnId);
            map.SetMaterialization(rowKey, AggregationKind.Sum);
            db.EntityFieldMaps.Add(map);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var binding = CellSourceBinding.Create(
                map.Id, doc.TableDefId, columnId, rowKey, AggregationKind.Sum, isStep: false,
                CellWindowSpec.Custom(-1, 26, 0, 0, 26, 0), allowManualOverride: true, author, Now);
            db.CellSourceBindings.Add(binding);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var (keptIn, instanceId, keptRowId) = routing && month == 11
                ? (Nov, november.TableInstanceId, november.RowIds[november.RowKeys.ToList().IndexOf(rowKey)])
                : (Oct, doc.TableInstanceId, rowId);
            db.CellSourceValues.Add(new CellSourceValue(
                binding.Id, instanceId, keptIn, 8_800_000m + month, 100m, 31, Now.AddDays(-30), Now, Now));
            db.CellFormulaOverrides.Add(CellFormulaOverride.ReplacingPi(
                new CellAddress(new PeriodKey(keptIn), keptRowId, columnId), instanceId, binding.Id, $"reason-of-M{month}", author, Now));
            db.FormulaErrors.Add(new FormulaError(
                doc.DocumentId, Oct, doc.TableInstanceId, doc.TableDefId, null, rowId, rowKey, columnId, formula.Id,
                FormulaError.ErrorKind, "DIV0", null, null, null, null, null, Now));
            var style = new CellStyle(address, author, Now);
            style.Apply("#FFEEAA", "#112233", true, author, Now);
            db.CellStyles.Add(style);
            await db.SaveChangesAsync().ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                             ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                 VALUES ({DateTime.UtcNow}, {Oct}, {doc.DocumentId}, {rowId}, {rowKey}, {columnId}, N'1', N'2', {author}, N'UserEdit', 0, 1);
                 """).ConfigureAwait(false);
        }

        return new Scenario(
            doc, codes[10], codes[11],
            await UserAsync(builder, doc, Oct, Oct).ConfigureAwait(false), await UserAsync(builder, doc, Oct, Nov).ConfigureAwait(false));
    }

    private static async Task<string> UserAsync(TestDocumentBuilder builder, TestDocument doc, int from, int to)
    {
        var name = $"soc_{Guid.NewGuid():N}"[..20];
        await using var db = builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"SOC{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("Slice owner columns"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(RoleAssignmentScope.Create([doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Read));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
