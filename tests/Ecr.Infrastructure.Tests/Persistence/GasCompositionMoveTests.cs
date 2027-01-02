// tests/Ecr.Infrastructure.Tests/Persistence/GasCompositionMoveTests.cs
using Ecr.Application.Registries;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// E05: the move of the gas composition from the registries into its own tables (<see cref="GasCompositionMigrationSql"/>). A database of its own: the
/// roles of the registries are unique in a database, other tests use them too.
/// </summary>
public sealed class GasCompositionMoveTests : IAsyncLifetime
{
    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_gasmove");

    private readonly Dictionary<string, int> _fields = new(StringComparer.Ordinal);

    private RegistryDef _streams = null!;
    private RegistryDef _cases = null!;
    private RegistryDef _rows = null!;
    private RegistryDef _components = null!;

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        await _sql.InitializeAsync();
        await using var db = _sql.CreateContext();
        // The codes of the registries are data: here they aren't the usual ones.
        _streams = await RegistryAsync(db, "MV_PIPES", "gas.stream", ("LEGACY_ID", CellDataType.Int), ("NUMBER", CellDataType.String), ("NAME", CellDataType.String), ("IS_ONSHORE", CellDataType.Bool));
        _cases = await RegistryAsync(db, "MV_STATES", "gas.case", ("STREAM", CellDataType.Lookup), ("CASE_NAME", CellDataType.String), ("T_C", CellDataType.Decimal), ("NO_COMPOSITION", CellDataType.Bool));
        _rows = await RegistryAsync(db, "MV_SHARES", "gas.composition", ("CASE", CellDataType.Lookup), ("COMPONENT", CellDataType.Lookup), ("MOL_PCT", CellDataType.Decimal));
        _components = await RegistryAsync(db, "MV_PARTS", "gas.component");
    }

    /// <inheritdoc />
    public Task DisposeAsync() => _sql.DisposeAsync();

    /// <summary>Mutation: leave out <c>NOT EXISTS</c> of the versions - the second run fails; round <c>MolPct</c> - the number differs.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Everything_moves_once_with_its_days_and_exact_numbers()
    {
        const decimal exact = 12.3456789012345678m;
        await using (var db = _sql.CreateContext())
        {
            var methane = await EntryAsync(db, _components, "P1");
            var ethane = await EntryAsync(db, _components, "P2");
            var north = await EntryAsync(db, _streams, "A41", null, null, ("LEGACY_ID", 41), ("NAME", "North"), ("IS_ONSHORE", true), ("NUMBER", "N-1"));
            var unnumbered = await EntryAsync(db, _streams, "B", null, null, ("NAME", "North"), ("IS_ONSHORE", false));
            var first = await EntryAsync(db, _cases, "V1", new DateOnly(2026, 1, 1), new DateOnly(2026, 7, 1), ("STREAM", north), ("CASE_NAME", "Design"), ("T_C", 15.5m));
            var second = await EntryAsync(db, _cases, "V2", new DateOnly(2026, 7, 1), null, ("STREAM", north), ("CASE_NAME", "Design"), ("NO_COMPOSITION", true));
            await EntryAsync(db, _cases, "V3", null, null, ("STREAM", unnumbered), ("CASE_NAME", "Design"));
            await EntryAsync(db, _rows, "R1", null, null, ("CASE", first), ("COMPONENT", methane), ("MOL_PCT", exact));
            await EntryAsync(db, _rows, "R2", null, null, ("CASE", first), ("COMPONENT", ethane));
            var off = await EntryAsync(db, _rows, "R3", null, null, ("CASE", second), ("COMPONENT", methane), ("MOL_PCT", 5m));
            await db.RegistryEntries.Where(e => e.Id == off).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));
        }

        await MoveAsync();
        await MoveAsync();

        await using var read = _sql.CreateContext();
        var streams = await read.GasStreams.AsNoTracking().OrderBy(s => s.StreamId).ToListAsync();
        Assert.Equal([(41, "A41", "N-1", true), (42, "B", null, false)], streams.Select(s => (s.StreamId, s.Code, s.Number, s.IsOnshore)));
        var cases = await read.GasCases.AsNoTracking().OrderBy(c => c.StreamId).ToListAsync();
        Assert.Equal([(streams[0].Id, "Design"), (streams[1].Id, "Design")], cases.Select(c => (c.StreamId, c.Name)));
        // What is stored about a stream or a version keeps pointing at it.
        Assert.Equal(streams.Select(s => s.Code), await read.RegistryEntries.Where(e => e.Id == streams[0].Id || e.Id == streams[1].Id).OrderBy(e => e.Id).Select(e => e.Code).ToListAsync());
        var versions = await read.GasCompositionVersions.AsNoTracking().OrderBy(v => v.Code).ToListAsync();
        Assert.Equal(
            [
                ("V1", cases[0].Id, new DateOnly(2026, 1, 1), new DateOnly(2026, 7, 1), 15.5m, false),
                ("V2", cases[0].Id, new DateOnly(2026, 7, 1), null, null, true),
                ("V3", cases[1].Id, (DateOnly?)null, (DateOnly?)null, (decimal?)null, false),
            ],
            versions.Select(v => (v.Code, v.CaseId, v.ValidFrom, v.ValidTo, v.TemperatureC, v.NoComposition)));
        var values = await read.GasCompositionValues.AsNoTracking().ToListAsync();
        Assert.Equal([exact, null], values.OrderBy(v => v.ComponentEntryId).Select(v => v.MolPct));
        Assert.All(values, v => Assert.Equal(versions[0].Id, v.VersionId));
    }

    /// <summary>Mutation: leave <c>@own</c> empty in <c>rpt.usp_GenerateRegistryViews</c> - a report goes on showing 90 and "Design".</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_report_reads_what_the_page_stores_in_the_columns_it_had()
    {
        await using (var db = _sql.CreateContext())
        {
            var methane = await EntryAsync(db, _components, "P1");
            var north = await EntryAsync(db, _streams, "A41", null, null, ("LEGACY_ID", 41), ("NAME", "North"), ("IS_ONSHORE", true));
            var version = await EntryAsync(db, _cases, "V1", new DateOnly(2026, 1, 1), null, ("STREAM", north), ("CASE_NAME", "Design"), ("T_C", 15.5m));
            await EntryAsync(db, _rows, "V1_P1", null, null, ("CASE", version), ("COMPONENT", methane), ("MOL_PCT", 90m));
        }

        await MoveAsync();
        await using var read = _sql.CreateContext();
        foreach (var registry in new[] { _streams.Id, _cases.Id, _rows.Id })
        {
            await read.Database.ExecuteSqlAsync($"EXEC rpt.usp_GenerateRegistryViews @RegistryDefId = {registry}, @Quiet = 1, @Throw = 1");
        }

        const string Report = """
            SELECT CONCAT_WS('|', r.[_EntryCode], r.COMPONENT_Code, CAST(r.MOL_PCT AS float), c.[_EntryCode], c.CASE_NAME, CAST(c.T_C AS float), c.[_ValidFrom], c.STREAM_Code,
                                  s.NAME, CAST(s.LEGACY_ID AS int), s.IS_ONSHORE) AS Value
              FROM rpt.reg_MV_SHARES AS r JOIN rpt.reg_MV_STATES AS c ON c.[_EntryId] = r.[CASE] JOIN rpt.reg_MV_PIPES AS s ON s.[_EntryId] = c.STREAM
            """;
        Assert.Equal(["V1_P1|P1|90|V1|Design|15.5|2026-01-01|A41|North|41|1"], await read.Database.SqlQueryRaw<string>(Report).ToListAsync());

        await read.GasCompositionValues.ExecuteUpdateAsync(s => s.SetProperty(v => v.MolPct, 80m));
        await read.GasCases.ExecuteUpdateAsync(s => s.SetProperty(c => c.Name, "Winter"));
        Assert.Equal(["V1_P1|P1|80|V1|Winter|15.5|2026-01-01|A41|North|41|1"], await read.Database.SqlQueryRaw<string>(Report).ToListAsync());
    }

    /// <summary>
    /// F448: a data set that starts from a level of the gas composition has a row for each flow, variant or component. The registry is found by its role:
    /// its code is not the usual one here. Mutation: give two levels of <c>rpt.fn_GasLevelRegistry</c> one role - the rows are of another level.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_data_set_starts_from_each_level_of_the_composition()
    {
        await using (var db = _sql.CreateContext())
        {
            var methane = await EntryAsync(db, _components, "P1");
            var ethane = await EntryAsync(db, _components, "P2");
            var north = await EntryAsync(db, _streams, "A41", null, null, ("LEGACY_ID", 41), ("NAME", "North"));
            await EntryAsync(db, _cases, "OLD", new DateOnly(2025, 1, 1), new DateOnly(2026, 1, 1), ("STREAM", north), ("CASE_NAME", "Design"));
            var version = await EntryAsync(db, _cases, "V1", new DateOnly(2026, 1, 1), null, ("STREAM", north), ("CASE_NAME", "Design"));
            await EntryAsync(db, _rows, "V1_P1", null, null, ("CASE", version), ("COMPONENT", methane), ("MOL_PCT", 90m));
            await EntryAsync(db, _rows, "V1_P2", null, null, ("CASE", version), ("COMPONENT", ethane), ("MOL_PCT", 10m));
        }

        await MoveAsync();
        Assert.Equal(["A41"], await RowsAsync(DatasetGasLevel.Flow, "_EntryCode"));
        Assert.Equal(["V1"], await RowsAsync(DatasetGasLevel.Variant, "_EntryCode"));
        Assert.Equal(["P1", "P2"], await RowsAsync(DatasetGasLevel.Component, "COMPONENT_Code"));

        // The registry of a level is known to be read by these data sets, the components themselves only through it.
        await using var read = _sql.CreateContext();
        var readers = new RegistryFieldReaderStore(read);
        Assert.Equal(["GasComponent"], (await readers.ListReportDatasetUsesAsync("MV_SHARES", "COMPONENT", default)).Select(u => u.Label));
        Assert.Empty(await readers.ListReportDatasetUsesAsync("MV_STATES", "CASE_NAME", default));

        async Task<List<string>> RowsAsync(DatasetGasLevel level, string column)
        {
            await using var db = _sql.CreateContext();
            var (store, code) = (new ReportDatasetStore(db), "Gas" + level);
            var source = new DatasetSourceSpec(
                null, string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.GasComposition, null, null, null, null, null,
                new Dictionary<string, DatasetMapSpec> { ["Code"] = new(ReportDatasetMapKind.Column, Column: column) },
                Base: new DatasetBaseSpec(
                    GasLevel: level, Drafts: DatasetRowsAnswer.LeaveOut, NotInForce: DatasetRowsAnswer.LeaveOut, InForce: DatasetInForceDay.Date,
                    InForceFrom: new DateOnly(2026, 6, 30)));
            var spec = new ReportDatasetSpec(
                ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null, [new("Code", ReportDatasetColumnKind.Text)], [source]);
            var id = (await store.CreateAsync(spec, DateTime.UtcNow, default))!.Value;
            var draft = (await store.GetDraftAsync(id, default))!;
            Assert.NotNull(await store.PublishDraftAsync(id, draft.RowVersion, 1, "test", DateTime.UtcNow, default));
            var made = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
            Assert.True(made.Action == "Created", $"{made.Action}: {made.Warning}");
            var read = "SELECT Code AS Value FROM rpt.ds_" + code;
            return [.. (await db.Database.SqlQueryRaw<string>(read).ToListAsync()).Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// An entry of a composition isn't deleted for good while the composition has it, and a component not even afterwards: an approved month reads the past.
    /// Mutation: count the components of today only - the last answer is empty.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task What_a_composition_has_or_had_is_in_use()
    {
        await using var db = _sql.CreateContext();
        var methane = await EntryAsync(db, _components, "P1");
        var unused = await EntryAsync(db, _components, "P2");
        var north = await EntryAsync(db, _streams, "A41", null, null, ("LEGACY_ID", 41), ("NAME", "North"));
        var version = await EntryAsync(db, _cases, "V1", new DateOnly(2026, 1, 1), null, ("STREAM", north), ("CASE_NAME", "Design"));
        await EntryAsync(db, _rows, "V1_P1", null, null, ("CASE", version), ("COMPONENT", methane), ("MOL_PCT", 90m));
        await MoveAsync();

        foreach (var (entry, uses) in new[] { (methane, 1), (unused, 0), (north, 1), (version, 1) })
        {
            Assert.Equal(uses, await UsesAsync(entry));
        }

        await db.GasCompositionValues.ExecuteDeleteAsync();
        Assert.Equal(1, await UsesAsync(methane));

        async Task<int> UsesAsync(long id)
        {
            await using var read = _sql.CreateContext();
            var found = await new RegistryStore(read).FindHardReferencesAsync(await read.RegistryEntries.SingleAsync(e => e.Id == id), default);
            return found.GetValueOrDefault(Ecr.Application.Ports.RegistryEntryHardReferences.GasComposition);
        }
    }

    /// <summary>Mutation: take the check of two versions from one day out - the update ends with a message of the index, not with the codes.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task What_would_be_lost_stops_the_update_and_is_named()
    {
        await using (var db = _sql.CreateContext())
        {
            var stream = await EntryAsync(db, _streams, "S1", null, null, ("LEGACY_ID", 1), ("NAME", "One"));
            await EntryAsync(db, _cases, "GOOD", new DateOnly(2026, 1, 1), null, ("STREAM", stream), ("CASE_NAME", "a"));
            await EntryAsync(db, _cases, "TWIN1", new DateOnly(2026, 1, 1), null, ("STREAM", stream), ("CASE_NAME", "b"));
            await EntryAsync(db, _cases, "TWIN2", new DateOnly(2026, 1, 1), null, ("STREAM", stream), ("CASE_NAME", "b"));
            await EntryAsync(db, _cases, "LONELY", null, null, ("CASE_NAME", "c"));
        }

        var refused = await Assert.ThrowsAsync<SqlException>(MoveAsync);

        Assert.Equal(50440, refused.Number);
        Assert.Contains(": LONELY, TWIN1, TWIN2", refused.Message, StringComparison.Ordinal);
        await using var read = _sql.CreateContext();
        Assert.False(await read.GasStreams.AnyAsync());
    }

    /// <summary>
    /// A calculation reads the same from the new tables as it did from the registries, then only the new tables; a moment before the move keeps what it had.
    /// Mutation: read the registries after the move - the changed share isn't seen; drop the lower bound of the moment - the past is empty.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_calculation_reads_the_same_after_the_move_and_the_past_stays()
    {
        long first;
        await using (var db = _sql.CreateContext())
        {
            var methane = await EntryAsync(db, _components, "P1");
            var north = await EntryAsync(db, _streams, "A41", null, null, ("LEGACY_ID", 41), ("NAME", "North"), ("IS_ONSHORE", true), ("NUMBER", "N-1"));
            first = await EntryAsync(db, _cases, "V1", new DateOnly(2026, 1, 1), new DateOnly(2026, 7, 1), ("STREAM", north), ("CASE_NAME", "Design"), ("T_C", 15.5m), ("NO_COMPOSITION", false));
            await EntryAsync(db, _cases, "V2", new DateOnly(2026, 7, 1), null, ("STREAM", north), ("CASE_NAME", "Design"), ("NO_COMPOSITION", true));
            await EntryAsync(db, _rows, "V1_P1", null, null, ("CASE", first), ("COMPONENT", methane), ("MOL_PCT", 12.3456789012345678m));
        }

        var before = await ReadAsync(null);
        var moment = await ServerTimeAsync();
        await MoveAsync();

        Assert.Equal(14, before.Count);
        Assert.Equal(before, await ReadAsync(null));

        await using (var db = _sql.CreateContext())
        {
            await db.GasCompositionValues.Where(v => v.VersionId == first).ExecuteUpdateAsync(s => s.SetProperty(v => v.MolPct, 50m));
        }

        Assert.Contains(await ReadAsync(null), line => line.Contains("MOL_PCT=50", StringComparison.Ordinal));
        Assert.Equal(before, await ReadAsync(moment));
    }

    /// <summary>What a calculation gets of the gas composition, without the ids of the shares: nothing stores them.</summary>
    private async Task<List<string>> ReadAsync(DateTime? asOf)
    {
        await using var db = _sql.CreateContext();
        int[] ids = [_streams.Id, _cases.Id, _rows.Id];
        var source = (RegistrySnapshotSource)await new RegistrySnapshotLoader(db).LoadSourceAsync(ids, asOf, CancellationToken.None);
        var fields = source.Registries.SelectMany(r => r.Fields).ToDictionary(f => f.Id, f => f.Code);
        var values = source.Values.ToLookup(v => v.EntryId);
        return
        [
            .. from e in source.Entries
               let id = e.RegistryDefId == _rows.Id ? 0 : e.Id
               let head = FormattableString.Invariant($"{e.RegistryDefId}/{id}/{e.Code}/{e.ValidFrom:yyyy-MM-dd}/{e.ValidTo:yyyy-MM-dd}/{e.IsActive}")
               from text in values[e.Id]
                   .Where(v => v.Numeric is not null || v.Text is not null || v.Bool is not null || v.RefEntryId is not null)
                   .Select(v => FormattableString.Invariant($"{head} {fields[v.FieldDefId]}={v.Numeric:0.################}{v.Text}{v.Bool}{v.RefEntryId}"))
               orderby text
               select text,
        ];
    }

    private async Task<DateTime> ServerTimeAsync()
    {
        await using var db = _sql.CreateContext();
        return (await db.Database.SqlQueryRaw<DateTime>("SELECT SYSUTCDATETIME() AS Value").ToListAsync())[0];
    }

    private async Task MoveAsync()
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(GasCompositionMigrationSql.Move, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<RegistryDef> RegistryAsync(EcrDbContext db, string code, string role, params (string Code, CellDataType Type)[] fields)
    {
        var registry = new RegistryDef(EcrCode.Create(code), Text(code), true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        await db.RegistryDefs.Where(r => r.Id == registry.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.SystemRole, role));
        foreach (var (name, type) in fields)
        {
            var field = new RegistryFieldDef(registry.Id, EcrCode.Create(name), Text(name), type, 0);
            db.RegistryFieldDefs.Add(field);
            await db.SaveChangesAsync();
            _fields[code + name] = field.Id;
        }

        return registry;
    }

    private async Task<long> EntryAsync(EcrDbContext db, RegistryDef registry, string code, DateOnly? from = null, DateOnly? to = null, params (string Field, object Value)[] values)
    {
        var entry = new RegistryEntry(registry.Id, EcrCode.Create(code), Text(code), 0, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        entry.SetValidity(from, to);
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        foreach (var (field, value) in values)
        {
            var cell = new RegistryValue(entry.Id, _fields[registry.Code + field]);
            cell.Set(
                value switch { long => CellDataType.Lookup, int => CellDataType.Int, decimal => CellDataType.Decimal, bool => CellDataType.Bool, _ => CellDataType.String },
                value is int whole ? (decimal)whole : value,
                null);
            db.RegistryValues.Add(cell);
        }

        await db.SaveChangesAsync();
        return entry.Id;
    }

    private static LocalizedText Text(string en) => new(new Dictionary<string, string> { ["en"] = en });
}
