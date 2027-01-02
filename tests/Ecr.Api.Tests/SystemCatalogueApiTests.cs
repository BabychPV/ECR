using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Registries.Flert;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>F400, portion 3: the catalogue over real definitions.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F400")]
public sealed class SystemCatalogueApiTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly string[] AllRights = ["Calculation.View", "Registry.View", "GasComposition.View"];
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    public async Task A_permit_table_is_described_once_with_its_grain_and_links()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        var limits = await PermitTableAsync(kit).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, kit, AllRights).ConfigureAwait(true);
        var permit = $"permit/{kit.TypeCode}";

        // The registries behind the permit are not shown a second time.
        var page = await GetAsync(client, $"?text={kit.TypeCode}").ConfigureAwait(true);
        Assert.Equal([permit, $"{permit}/LIMITS"], page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("address").GetString()));
        Assert.Equal(0, (await GetAsync(client, $"?text={limits}").ConfigureAwait(true)).GetProperty("total").GetInt32());

        var described = await DescribeAsync(client, permit, $"{permit}/LIMITS", $"{permit}/NONE").ConfigureAwait(true);
        var header = described[0];
        var table = described[1];
        Assert.Equal("permitTableRow", table.GetProperty("item").GetProperty("grain").GetString());
        Assert.Equal("inForce", table.GetProperty("item").GetProperty("time").GetString());
        Assert.Equal("Limits", table.GetProperty("item").GetProperty("names").GetProperty("kz").GetString());
        Assert.Equal("Task type", table.GetProperty("item").GetProperty("ownerNames").GetProperty("ru").GetString());
        Assert.Equal([(permit, false, "PERMIT")], Links(table));
        Assert.Contains(($"{permit}/LIMITS", true, "PERMIT"), Links(header));
        Assert.Equal(["PERMIT", "VALUE"], Fields(table));
        Assert.False(described[2].GetProperty("found").GetBoolean());
    }

    [Fact]
    public async Task Every_kind_is_found_and_described_with_its_fields()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        _ = await PermitTableAsync(kit).ConfigureAwait(true);
        var table = await PublishedTableAsync(kit).ConfigureAwait(true);
        var registry = (await RegistriesAsync(1).ConfigureAwait(true)).Single();
        var (pi, result) = await CalculationAsync().ConfigureAwait(true);
        await GasAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, kit, AllRights).ConfigureAwait(true);
        string[] addresses =
            [table, registry, $"permit/{kit.TypeCode}", $"permit/{kit.TypeCode}/LIMITS", "gas/flow", "gas/variant", "gas/component", pi, result];

        var described = await DescribeAsync(client, addresses).ConfigureAwait(true);

        Assert.All(described, d => Assert.True(d.GetProperty("found").GetBoolean(), d.GetProperty("address").GetString()));
        Assert.Equal(
            ["table", "registry", "permit", "permitTable", "gas", "gas", "gas", "pi", "result"],
            described.Select(d => d.GetProperty("item").GetProperty("kind").GetString()));
        Assert.All(described, d => Assert.NotEmpty(Fields(d)));

        // A column of the document that points to the permit leads to the permit, not to the registry behind it.
        Assert.Contains(($"permit/{kit.TypeCode}", false), Links(described[0]).Select(l => (l.To, l.Many)));
        Assert.Equal(["EFID", "Y"], Fields(described[7]));
        Assert.Equal(["Y"], Fields(described[8]));

        // The key and the unit of a PI calculation: from its key columns and from the results of its methodology.
        var ofPi = described[7].GetProperty("fields").EnumerateArray().ToList();
        Assert.Equal([true, false], ofPi.Select(f => f.GetProperty("isKey").GetBoolean()));
        Assert.Equal(described[8].GetProperty("fields")[0].GetProperty("unitCode").GetString(), ofPi[1].GetProperty("unitCode").GetString());
        Assert.NotNull(ofPi[1].GetProperty("unitCode").GetString());
        Assert.Equal([("input", "EventNo"), ("result", "Y")], ofPi.Select(f => (f.GetProperty("role").GetString()!, f.GetProperty("sourceName").GetString()!)));
        Assert.Equal("piEvent", described[7].GetProperty("item").GetProperty("grain").GetString());

        // What a script gets inserted compiles today, for every kind that says yes; a permit gives the code of its registry instead.
        var uses = described.Select(d => d.GetProperty("item").GetProperty("script")).ToList();
        Assert.Equal(
            ["yes", "yes", "notYet", "notYet", "yes", "yes", "yes", "notYet", "notYet"], uses.Select(u => u.GetProperty("state").GetString()));
        foreach (var use in uses.Where(u => u.GetProperty("state").GetString() == "yes"))
        {
            Compiles(use.GetProperty("insert").GetString()!);
        }

        Assert.All(uses, u => Assert.Equal(u.GetProperty("state").GetString() == "yes", u.GetProperty("reason").ValueKind == JsonValueKind.Null));
        // The last day of the period starts at midnight there, so the events of that day would be missed.
        Assert.Equal("eventEnd", uses[7].GetProperty("reason").GetString());
        Assert.All(described.Skip(1).Take(6), d => Assert.False(string.IsNullOrEmpty(d.GetProperty("item").GetProperty("registryCode").GetString())));
        Assert.Equal(
            ["yes", "join", "join", "join", "join", "join", "join", "yes", "notYet"],
            described.Select(d => d.GetProperty("item").GetProperty("dataset").GetProperty("state").GetString()));

        // Codes come in any case; a page of one kind has only this kind.
        Assert.True((await DescribeAsync(client, pi.ToLowerInvariant()).ConfigureAwait(true))[0].GetProperty("found").GetBoolean());
        var ofKind = await GetAsync(client, "?kind=pi").ConfigureAwait(true);
        Assert.All(ofKind.GetProperty("items").EnumerateArray(), i => Assert.Equal("pi", i.GetProperty("kind").GetString()));
    }

    /// <summary>Every kind says its unit, its key and its time as the definition has them.</summary>
    [Fact]
    public async Task Unit_key_and_time_of_every_kind_are_those_of_the_definition()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        _ = await PermitTableAsync(kit).ConfigureAwait(true);
        await using (var db = sql.CreateContext())
        {
            // A table that does not depend on the period, with a key.
            var id = kit.Document.TableDefId;
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.Static} WHERE Id = {id}").ConfigureAwait(true);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.ColumnDef SET IsBusinessKey = 1 WHERE Id = (SELECT MIN(Id) FROM cfg.ColumnDef WHERE TableDefId = {id} AND IsDeleted = 0)").ConfigureAwait(true);
        }

        var table = await PublishedTableAsync(kit).ConfigureAwait(true);
        var registry = (await RegistriesAsync(1).ConfigureAwait(true)).Single();
        await GasAsync().ConfigureAwait(true);
        var (_, single) = await CalculationAsync().ConfigureAwait(true);
        var days = new List<string>();
        int unit;
        string unitCode;
        await using (var db = sql.CreateContext())
        {
            (unit, unitCode) = await db.Units.OrderBy(u => u.Id).Select(u => new ValueTuple<int, string>(u.Id, u.Code)).FirstAsync().ConfigureAwait(true);
            var code = registry["registry/".Length..];
            var own = await db.RegistryDefs.Where(r => r.Code == code).Select(r => r.Id).SingleAsync().ConfigureAwait(true);
            var limits = await db.PermitTypeTables.Where(t => t.Code == "LIMITS" && db.PermitTypeDefs.Any(p => p.Id == t.PermitTypeDefId && p.HeaderRegistryDefId == kit.Registry))
                .Select(t => t.RegistryDefId).SingleAsync().ConfigureAwait(true);
            foreach (var id in new[] { own, limits, kit.Registry })
            {
                var measured = new RegistryFieldDef(id, EcrCode.Create($"M{_tag}"), Text("Measured"), CellDataType.Decimal, 90);
                measured.MarkKey(true);
                measured.MeasureIn(unit);
                db.RegistryFieldDefs.Add(measured);
            }

            var source = await db.CalcSubjects.Where(s => s.Code == "PI" + _tag).Select(s => new { s.DataSourceId, s.MethodologyId }).SingleAsync().ConfigureAwait(true);
            foreach (var grain in new[] { CalcSubjectGrain.Day, CalcSubjectGrain.Month })
            {
                var subject = new CalcSubject($"PI{_tag}{grain}", "Rows", source.DataSourceId, "SELECT 1", "EventNo;Part", null, source.MethodologyId, grain);
                db.CalcSubjects.Add(subject);
                await db.SaveChangesAsync().ConfigureAwait(true);
                db.CalcSubjectViewColumns.AddRange(
                    new CalcSubjectViewColumn(subject.Id, 1, CalcSubjectViewColumnKind.Input, "Part", "PART", "Number", true),
                    new CalcSubjectViewColumn(subject.Id, 2, CalcSubjectViewColumnKind.Input, "Remark", "REMARK", "Text", true),
                    new CalcSubjectViewColumn(subject.Id, 3, CalcSubjectViewColumnKind.Input, "Flow", "FLOW", "Number", true));
                days.Add($"pi/{subject.Code}");
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var mixed = await MethodologyAsync("MIXED", (2024, "Y")).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, kit, AllRights).ConfigureAwait(true);
        var described = await DescribeAsync(
            client, table, registry, $"permit/{kit.TypeCode}", $"permit/{kit.TypeCode}/LIMITS", "gas/flow", days[0], days[1], single, $"result/{mixed}")
            .ConfigureAwait(true);

        Assert.Equal(
            [("tableRow", "none"), ("entry", "none"), ("permit", "inForce"), ("permitTableRow", "inForce"), ("gasFlow", "inForce"), ("piDay", "month"),
                ("piMonth", "month"), ("result", "month"), ("substanceResult", "month")],
            described.Select(d => (d.GetProperty("item").GetProperty("grain").GetString()!, d.GetProperty("item").GetProperty("time").GetString()!)));
        Assert.Contains(described[0].GetProperty("fields").EnumerateArray(), f => f.GetProperty("isKey").GetBoolean());
        foreach (var d in described.Skip(1).Take(3))
        {
            var field = d.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("code").GetString() == $"M{_tag}");
            Assert.Equal((true, unitCode), (field.GetProperty("isKey").GetBoolean(), field.GetProperty("unitCode").GetString()));
        }

        foreach (var d in described.Skip(5).Take(2))
        {
            Assert.Equal([true, false, false], d.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("isKey").GetBoolean()));

            // The example reads a number that is no key, and says that without keys it is the newest row of any object.
            var use = d.GetProperty("item").GetProperty("script");
            Assert.Equal(("yes", "newestOfAnyKey"), (use.GetProperty("state").GetString(), use.GetProperty("reason").GetString()));
            Assert.Contains("\"Flow\"", use.GetProperty("insert").GetString(), StringComparison.Ordinal);
            Compiles(use.GetProperty("insert").GetString()!);
        }

        Assert.Equal([false, true], described.Skip(7).Select(d => d.GetProperty("fields")[0].GetProperty("perSubstance").GetBoolean()));
        Assert.All(described.Skip(7), d => Assert.Equal(unitCode, d.GetProperty("fields")[0].GetProperty("unitCode").GetString()));
    }

    /// <summary>The version in force today; with none in force the next one, so that a new methodology is not missing without a word.</summary>
    [Fact]
    public async Task A_methodology_that_comes_into_force_later_is_described_by_its_next_version()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        var later = await MethodologyAsync("LATER", (2091, "FAR"), (2090, "NEXT")).ConfigureAwait(true);
        var today = await MethodologyAsync("TODAY", (2024, "OLD"), (2025, "NOW"), (2090, "NEXT")).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, kit, AllRights).ConfigureAwait(true);

        var described = await DescribeAsync(client, $"result/{later}", $"result/{today}").ConfigureAwait(true);

        Assert.Equal(["NEXT"], Fields(described[0]));
        Assert.Equal(["NOW"], Fields(described[1]));
    }

    /// <summary>As the list of registries says it: a part of a registry with dates is read as of a date too, at any depth.</summary>
    [Fact]
    public async Task A_registry_composed_into_a_temporal_one_is_bound_to_time()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        var plain = (await RegistriesAsync(1).ConfigureAwait(true)).Single();
        var codes = new[] { $"TOP{_tag}", $"PART{_tag}", $"DEEP{_tag}" };
        await using (var db = sql.CreateContext())
        {
            RegistryDef? owner = null;
            foreach (var code in codes)
            {
                var registry = new RegistryDef(EcrCode.Create(code), Text(code), isTemporal: owner is null);
                db.RegistryDefs.Add(registry);
                await db.SaveChangesAsync().ConfigureAwait(true);
                if (owner is not null)
                {
                    var field = new RegistryFieldDef(registry.Id, EcrCode.Create("OWNER"), Text("Owner"), CellDataType.Lookup, 1);
                    field.PointTo(owner.Id);
                    field.ComposeInto(ParentDeletePolicy.Restrict);
                    db.RegistryFieldDefs.Add(field);
                    await db.SaveChangesAsync().ConfigureAwait(true);
                }

                owner = registry;
            }
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, kit, AllRights).ConfigureAwait(true);
        var described = await DescribeAsync(client, [.. codes.Select(c => $"registry/{c}"), plain]).ConfigureAwait(true);

        Assert.Equal(
            ["inForce", "inForce", "inForce", "none"], described.Select(d => d.GetProperty("item").GetProperty("time").GetString()));
    }

    /// <summary>One person's view never answers another, although the definitions are read once for both.</summary>
    [Fact]
    public async Task What_one_person_sees_is_not_given_to_the_next()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        var address = $"permit/{kit.TypeCode}";
        using var app = new EcrApiFactory(sql);
        using var all = await SignInAsync(app, kit, AllRights).ConfigureAwait(true);
        using var script = await SignInAsync(app, kit, ["Calculation.View"]).ConfigureAwait(true);
        var deniedName = await kit.UserAsync(AllRights, project: false, GrantLevel.Read, deny: true).ConfigureAwait(true);
        using var denied = await MyPermitTasksApiTests.Kit.SignInAsync(app, deniedName).ConfigureAwait(true);
        using var nobody = await SignInAsync(app, kit, ["Registry.View"]).ConfigureAwait(true);

        Assert.True((await DescribeAsync(all, address).ConfigureAwait(true))[0].GetProperty("found").GetBoolean());
        foreach (var other in new[] { script, denied })
        {
            Assert.False((await DescribeAsync(other, address).ConfigureAwait(true))[0].GetProperty("found").GetBoolean());
            var page = await GetAsync(other, $"?text={kit.TypeCode}").ConfigureAwait(true);
            Assert.Equal(0, page.GetProperty("total").GetInt32());
            Assert.True(page.GetProperty("notShown").GetInt32() > 0);
        }

        using var refused = await nobody.GetAsync(Route(string.Empty)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    /// <summary>The list of registries and the catalogue show the same registries to the same person.</summary>
    [Fact]
    public async Task The_registries_are_those_of_the_list_of_registries()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        _ = await PermitTableAsync(kit).ConfigureAwait(true);
        await GasAsync().ConfigureAwait(true);
        var codes = (await RegistriesAsync(2).ConfigureAwait(true)).Select(a => a["registry/".Length..]).ToList();
        int own;
        await using (var db = sql.CreateContext())
        {
            own = await db.RegistryDefs.Where(r => r.Code == codes[0]).Select(r => r.Id).SingleAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        var list = new Uri("/api/v1/registries", UriKind.Relative);
        foreach (var deny in new[] { false, true })
        {
            var name = await kit.UserAsync(AllRights, project: false, GrantLevel.Read, deny, own).ConfigureAwait(true);
            using var client = await MyPermitTasksApiTests.Kit.SignInAsync(app, name).ConfigureAwait(true);
            var listed = JsonDocument.Parse(await client.GetStringAsync(list).ConfigureAwait(true)).RootElement
                .EnumerateArray().Select(r => r.GetProperty("code").GetString()!).Order(StringComparer.Ordinal).ToList();
            var shown = (await CodesAsync(client, "registry").ConfigureAwait(true)).Concat(await CodesAsync(client, "gas").ConfigureAwait(true))
                .Order(StringComparer.Ordinal).ToList();
            Assert.Equal(listed, shown);
            Assert.Contains(codes[1], shown);
            Assert.Equal(!deny, shown.Contains(codes[0]));
        }

        // A grant for one registry without the right: the list refuses, the catalogue shows no registry.
        var granted = await kit.UserAsync(["Calculation.View"], project: false, GrantLevel.Read, registryId: own).ConfigureAwait(true);
        using var one = await MyPermitTasksApiTests.Kit.SignInAsync(app, granted).ConfigureAwait(true);
        using var refused = await one.GetAsync(list).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Empty(await CodesAsync(one, "registry").ConfigureAwait(true));
    }

    [Fact]
    public async Task Fifty_addresses_cost_the_commands_of_one()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        var registries = await RegistriesAsync(51).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql, revisionWindow: TimeSpan.FromMinutes(10));
        using var client = await SignInAsync(app, kit, AllRights).ConfigureAwait(true);
        _ = await DescribeAsync(client, $"permit/{kit.TypeCode}").ConfigureAwait(true);

        var one = await CommandsAsync(app, client, registries[..1]).ConfigureAwait(true);
        var fifty = await CommandsAsync(app, client, registries[1..]).ConfigureAwait(true);
        var again = await CommandsAsync(app, client, registries[1..]).ConfigureAwait(true);
        output.WriteLine($"one address: {one.Count} commands, fifty: {fifty.Count}, fifty kept: {again.Count}");

        Assert.Equal(4, fifty.Count(IsDetail));
        Assert.Equal(one.Count(IsDetail), fifty.Count(IsDetail));
        Assert.Equal(0, again.Count(IsDetail));
        Assert.True(fifty.Count <= one.Count + 7, "Only the list itself may have run out in between.");

        using var refused = await client.PostAsJsonAsync(Route("/describe"), new { addresses = registries }).ConfigureAwait(true);
        var text = await refused.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("50", text, StringComparison.Ordinal);
    }

    private static void Compiles(string insert)
    {
        var script = insert.StartsWith("rows ", StringComparison.Ordinal) ? $"{insert}\noutput Y: kg = 1;" : $"rows from T1;\nvar a = {insert};\noutput Y: kg = a;";
        var compiled = ScriptCompiler.Compile(script, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.True(compiled.IsSuccess, $"{script}: {string.Join("; ", compiled.Diagnostics)}");
    }

    private static bool IsDetail(string command)
        => !command.Contains("[TemplateVersion]", StringComparison.Ordinal) && !command.Contains("[cfg].[RegistryDef]", StringComparison.Ordinal)
           && !command.Contains("[calc].[CalcSubject] ", StringComparison.Ordinal)
           && (command.Contains("[cfg].[ColumnDef]", StringComparison.Ordinal) || command.Contains("[cfg].[RegistryFieldDef]", StringComparison.Ordinal)
               || command.Contains("[calc].[CalcSubjectViewColumn]", StringComparison.Ordinal)
               || (command.Contains("[calc].[MethodologyOutput]", StringComparison.Ordinal) && !command.Contains("[calc].[Methodology]", StringComparison.Ordinal)));

    private static Uri Route(string rest) => new("/api/v1/catalogue" + rest, UriKind.Relative);

    private static List<string> Fields(JsonElement described)
        => [.. described.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("code").GetString()!)];

    private static List<(string To, bool Many, string Field)> Links(JsonElement described)
        => [.. described.GetProperty("links").EnumerateArray()
            .Select(l => (l.GetProperty("to").GetString()!, l.GetProperty("many").GetBoolean(), l.GetProperty("field").GetString()!))];

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, MyPermitTasksApiTests.Kit kit, string[] permissions)
        => await MyPermitTasksApiTests.Kit.SignInAsync(app, await kit.UserAsync(permissions, project: false).ConfigureAwait(false)).ConfigureAwait(false);

    private static async Task<JsonElement> GetAsync(HttpClient client, string query)
    {
        using var response = await client.GetAsync(Route(query)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<List<string>> CodesAsync(HttpClient client, string kind)
    {
        var codes = new List<string>();
        string? cursor = null;
        do
        {
            var page = await GetAsync(client, $"?kind={kind}&cursor={Uri.EscapeDataString(cursor ?? string.Empty)}").ConfigureAwait(false);
            codes.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()!));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        return codes;
    }

    private static async Task<List<JsonElement>> DescribeAsync(HttpClient client, params string[] addresses)
    {
        using var response = await client.PostAsJsonAsync(Route("/describe"), new { addresses }).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        var described = JsonDocument.Parse(text).RootElement.Clone().EnumerateArray().ToList();
        Assert.Equal(addresses, described.Select(d => d.GetProperty("address").GetString()!));
        return described;
    }

    private static async Task<List<string>> CommandsAsync(EcrApiFactory app, HttpClient client, string[] addresses)
    {
        var trace = ActivityTraceId.CreateRandom();
        var commands = new List<string>();
        bool Mine(DbCommand command)
        {
            if (Activity.Current?.TraceId != trace)
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(command.CommandText);
            }

            return true;
        }

        using (new SqlClientCommandCounter(new CommandTally(), Mine))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Route("/describe")) { Content = JsonContent.Create(new { addresses }) };
            request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            Assert.True(response.IsSuccessStatusCode, app.ErrorsText);
        }

        return commands;
    }

    /// <summary>A table of the permit type of the kit; returns the code of the registry behind it.</summary>
    private async Task<string> PermitTableAsync(MyPermitTasksApiTests.Kit kit)
    {
        await using var db = sql.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"LIM{_tag}"), Text("Behind the limits"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var owner = new RegistryFieldDef(registry.Id, EcrCode.Create("PERMIT"), Text("Permit"), CellDataType.Lookup, 1);
        owner.PointTo(kit.Registry);
        owner.ComposeInto(ParentDeletePolicy.Restrict);
        db.RegistryFieldDefs.AddRange(owner, new RegistryFieldDef(registry.Id, EcrCode.Create("VALUE"), Text("Value"), CellDataType.Decimal, 2));
        var type = await db.PermitTypeDefs.SingleAsync(t => t.HeaderRegistryDefId == kit.Registry).ConfigureAwait(false);
        db.PermitTypeTables.Add(new PermitTypeTable(type.Id, EcrCode.Create("LIMITS"), Text("Limits"), 1, registry.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return registry.Code;
    }

    private async Task<string> PublishedTableAsync(MyPermitTasksApiTests.Kit kit)
    {
        await using var db = sql.CreateContext();
        var id = kit.Document.TemplateVersionId;
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {id}").ConfigureAwait(false);
        var names = await (from t in db.TableDefs
                           join s in db.SheetDefs on t.SheetDefId equals s.Id
                           join v in db.TemplateVersions on s.TemplateVersionId equals v.Id
                           join p in db.Templates on v.TemplateId equals p.Id
                           where t.Id == kit.Document.TableDefId
                           select new { Template = p.Code, Sheet = s.Code, Table = t.Code }).SingleAsync().ConfigureAwait(false);
        return $"template/{names.Template}/{names.Sheet}/{names.Table}";
    }

    private async Task<string[]> RegistriesAsync(int count)
    {
        await using var db = sql.CreateContext();
        var registries = Enumerable.Range(0, count)
            .Select(i => new RegistryDef(EcrCode.Create($"CAT{_tag}_{i:D2}"), Text($"Registry {i}"), isTemporal: false)).ToList();
        db.RegistryDefs.AddRange(registries);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RegistryFieldDefs.AddRange(registries.Select(r => new RegistryFieldDef(r.Id, EcrCode.Create("NAME"), Text("Name"), CellDataType.String, 1)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return [.. registries.Select(r => $"registry/{r.Code}")];
    }

    private async Task<(string Pi, string Result)> CalculationAsync()
    {
        await using var db = sql.CreateContext();
        var now = DateTime.UtcNow;
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        var source = new DataSource(EcrCode.Create($"SRC{_tag}"), Text("Source"), ExternalTransport.Sql, "sql://test", $"secret-{_tag}");
        var methodology = new Methodology(EcrCode.Create($"MET{_tag}"), Text("Methodology"));
        db.DataSources.Add(source);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, now);
        version.Publish(2, "test", new DateOnly(2025, 1, 1), testsPassed: true, now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var forRow = new MethodologyOutput(version.Id, EcrCode.Create("Y"), unit, 1);
        forRow.SetPerSubstance(false);
        db.MethodologyOutputs.Add(forRow);
        var subject = new CalcSubject($"PI{_tag}", "Events", source.Id, "SELECT 1", "EventNo", null, methodology.Id, CalcSubjectGrain.Event);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.CalcSubjectViewColumns.AddRange(
            new CalcSubjectViewColumn(subject.Id, 1, CalcSubjectViewColumnKind.Input, "EventNo", "EFID", "Text", true),
            new CalcSubjectViewColumn(subject.Id, 2, CalcSubjectViewColumnKind.Output, "Y", "Y", "Number", true),
            new CalcSubjectViewColumn(subject.Id, 3, CalcSubjectViewColumnKind.Service, "HASH", "HASH", "Text", false));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return ($"pi/{subject.Code}", $"result/{methodology.Code}");
    }

    /// <summary>A methodology with a published version for each year, each with one result of its own; returns its code.</summary>
    private async Task<string> MethodologyAsync(string name, params (int Year, string Result)[] versions)
    {
        await using var db = sql.CreateContext();
        var now = DateTime.UtcNow;
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        var methodology = new Methodology(EcrCode.Create($"{name}{_tag}"), Text(name));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var (year, result) in versions)
        {
            var version = new MethodologyVersion(methodology.Id, $"{year}.0", CalculationLevel.Configuration, 1, now);
            version.Publish(2, "test", new DateOnly(year, 1, 1), testsPassed: true, now);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.MethodologyOutputs.Add(new MethodologyOutput(version.Id, EcrCode.Create(result), unit, 1));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return methodology.Code;
    }

    /// <summary>The registries of the three roles, those of the shared database or new ones.</summary>
    private async Task GasAsync()
    {
        await using var db = sql.CreateContext();
        foreach (var role in new[] { FlertCompositionSchema.StreamRole, FlertCompositionSchema.CaseRole, FlertCompositionSchema.CompositionRole })
        {
            var registry = await db.RegistryDefs.SingleOrDefaultAsync(r => r.SystemRole == role).ConfigureAwait(false);
            if (registry is null)
            {
                registry = new RegistryDef(EcrCode.Create($"G{_tag}_{role[4..].ToUpperInvariant()}"), Text(role), isTemporal: false);
                registry.AssignSystemRole(role);
                db.RegistryDefs.Add(registry);
                await db.SaveChangesAsync().ConfigureAwait(false);
            }

            if (!await db.RegistryFieldDefs.AnyAsync(f => f.RegistryDefId == registry.Id && f.RetiredAt == null).ConfigureAwait(false))
            {
                db.RegistryFieldDefs.Add(new RegistryFieldDef(registry.Id, EcrCode.Create("NAME"), Text("Name"), CellDataType.String, 1));
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }
    }
}
