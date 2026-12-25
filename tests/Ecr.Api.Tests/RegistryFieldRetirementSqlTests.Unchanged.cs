using Ecr.Application.Registries.Export;
using Ecr.Application.Registries.Rows;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class RegistryFieldRetirementSqlTests
{
    /// <summary>
    /// Every table outside the description of registries and the journal, and every report view: retiring and bringing back a
    /// field writes none of them. Approved months, published versions and report data live there.
    /// </summary>
    private const string OutsideRegistryDefinition =
        """
        DECLARE @sql nvarchar(max) = N'';
        SELECT @sql += N'INSERT INTO @r SELECT N''' + s.name + N'.' + t.name + N''', COUNT_BIG(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM '
                       + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N';'
          FROM sys.tables AS t JOIN sys.schemas AS s ON s.schema_id = t.schema_id
         WHERE s.name IN (N'cfg', N'dic', N'doc', N'calc', N'rpt', N'ext', N'wf')
           AND t.name NOT LIKE N'RegistryDef%' AND t.name NOT LIKE N'RegistryFieldDef%';
        SET @sql = N'DECLARE @r TABLE (Name nvarchar(300), N bigint, C int);' + @sql
                 + N'INSERT INTO @r SELECT s.name + N''.'' + v.name, 1, CHECKSUM(m.definition) FROM sys.views AS v'
                 + N' JOIN sys.schemas AS s ON s.schema_id = v.schema_id JOIN sys.sql_modules AS m ON m.object_id = v.object_id'
                 + N' WHERE s.name = N''rpt'';'
                 + N'SELECT CONCAT(Name, N'' '', N, N'' '', C) AS Value FROM @r ORDER BY Name;';
        EXEC sys.sp_executesql @sql;
        """;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Retiring_and_bringing_back_a_field_changes_no_data_no_report_view_and_no_export()
    {
        var registry = await SeedRegistryAsync(entries: 3);
        await PublishAsync(await SeedDraftAsync(await SeedRegistryAsync(entries: 1)), Substitute.For<IAuditWriter>());
        var before = await OtherDataAsync();
        var file = await ExportAsync(registry);

        var version = await RetireAsync(registry, "Area", registry.DefinitionVersion);

        Assert.Equal(before, await OtherDataAsync());
        Assert.Equal(file, await ExportAsync(registry));

        await using (var db = Context())
        {
            await Retirement(db).BringBackAsync(registry.Code, "Area", "needed again", $"\"{version}\"", CancellationToken.None);
        }

        Assert.Equal(before, await OtherDataAsync());
        Assert.Equal(file, await ExportAsync(registry));
    }

    /// <summary>The rule holds for a registry of another shape: a dated one, a text field nobody else knows.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_field_of_a_dated_registry_is_retired_and_its_values_stay()
    {
        int registryId, version, fieldId;
        string code;
        await using (var db = Context())
        {
            var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var registry = new RegistryDef(Ecr.Domain.ValueObjects.EcrCode.Create("RV" + tag), Text("Vehicles " + tag), isTemporal: true);
            db.RegistryDefs.Add(registry);
            await db.SaveChangesAsync();
            var plate = new RegistryFieldDef(
                registry.Id, Ecr.Domain.ValueObjects.EcrCode.Create("Plate"), Text("Plate"), CellDataType.String, 1);
            plate.MarkKey(true);
            var note = new RegistryFieldDef(
                registry.Id, Ecr.Domain.ValueObjects.EcrCode.Create("OldNote"), Text("Old note"), CellDataType.String, 2);
            db.RegistryFieldDefs.AddRange(plate, note);
            await db.SaveChangesAsync();
            var entry = new RegistryEntry(registry.Id, Ecr.Domain.ValueObjects.EcrCode.Create("V" + tag), Text("Vehicle"));
            db.RegistryEntries.Add(entry);
            var value = new RegistryValue(entry, note.Id);
            value.Set(CellDataType.String, "kept", unitId: null);
            db.RegistryValues.Add(value);
            await db.SaveChangesAsync();
            (registryId, code, version, fieldId) = (registry.Id, registry.Code, registry.DefinitionVersion, note.Id);
        }

        int next;
        await using (var db = Context())
        {
            next = await Retirement(db).RetireAsync(code, "OldNote", "no longer collected", $"\"{version}\"", CancellationToken.None);
        }

        await using var check = Context();
        Assert.True(next > version);
        Assert.True(await check.RegistryFieldDefs.AsNoTracking().AnyAsync(f => f.Id == fieldId && f.RetiredAt != null));
        Assert.Equal("kept", await check.RegistryValues.AsNoTracking()
            .Where(v => v.RegistryFieldDefId == fieldId).Select(v => v.ValueString).SingleAsync());
        Assert.Equal(registryId, await check.RegistryFieldDefs.AsNoTracking().Where(f => f.Id == fieldId)
            .Select(f => f.RegistryDefId).SingleAsync());
    }

    private async Task<int> RetireAsync(RegistryDef registry, string field, int version)
    {
        await using var db = Context();
        return await Retirement(db).RetireAsync(registry.Code, field, "no longer collected", $"\"{version}\"", CancellationToken.None);
    }

    private async Task<List<string>> OtherDataAsync()
    {
        await using var db = Context();
        return await db.Database.SqlQueryRaw<string>(OutsideRegistryDefinition).ToListAsync();
    }

    /// <summary>The CSV export of the registry, as a person downloads it.</summary>
    private async Task<string> ExportAsync(RegistryDef registry)
    {
        var (user, clock) = Actors();
        var access = Access(ExportRegistryHandler.Permission);
        await using var db = Context();
        var store = new RegistryStore(db);
        var handler = new ExportRegistryHandler(
            store,
            new GetRegistryRowsHandler(store, new RegistryRowsQuery(db), new Ecr.Application.Registries.RegistryResolver(), access, user),
            new RegistryKeyStore(db), Substitute.For<IRegistryWorkbookWriter>(), Substitute.For<IAuditWriter>(), access, user, clock);
        var file = await handler.HandleAsync(registry.Code, "csv", asOf: null, maxRows: 100, CancellationToken.None);
        using var reader = new StreamReader(file.Content);
        return await reader.ReadToEndAsync();
    }
}
