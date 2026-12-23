// tests/Ecr.Infrastructure.Tests/Persistence/ReclassifySourceEntitiesSqlTests.cs
using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-debts-1216, D3d: the reclassification writes into the database and its way back restores every row. The other tests of the
/// handler use a store in memory; here the real one, with the journal the way back reads.
/// </summary>
/// <remarks>Fails without the write of the kind, and without the journal: the way back takes only rows the reclassification changed.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "integ-debts-1216")]
public sealed class ReclassifySourceEntitiesSqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task The_kinds_are_written_and_the_way_back_restores_them()
    {
        var (sourceId, before) = await ArrangeAsync();

        var preview = await RunAsync(sourceId, apply: false, revert: false);
        Assert.False(preview.Applied);
        Assert.Equal(before, await RowsAsync(sourceId));

        var written = await RunAsync(sourceId, apply: true, revert: false);
        Assert.True(written.Applied);
        Assert.Equal(preview.Items.Select(i => (i.Id, i.ToKind, i.Reason)), written.Items.Select(i => (i.Id, i.ToKind, i.Reason)));
        Assert.Equal(
            [
                "Pump1|Element|", "Pump1|Flow|Attribute|Pump1", "Tank|ElementTemplate|", "Tank|Level|TemplateAttribute|Tank",
                "Valve9|Flow|Attribute|",
            ],
            await RowsAsync(sourceId));

        var back = await RunAsync(sourceId, apply: true, revert: true);
        Assert.True(back.Applied);
        Assert.Equal(before, await RowsAsync(sourceId));
    }

    /// <summary>Code, kind and owner of every row, by code.</summary>
    private async Task<List<string>> RowsAsync(int sourceId)
    {
        await using var db = sql.CreateContext();
        var rows = await db.SourceEntities.AsNoTracking().Where(e => e.DataSourceId == sourceId).ToListAsync();
        var codes = rows.ToDictionary(e => e.Id, e => e.Code);
        return [.. rows.Select(e => $"{e.Code}|{e.Kind}|{(e.OwnerEntityId is { } owner ? codes[owner] : string.Empty)}").Order(StringComparer.Ordinal)];
    }

    private async Task<SourceEntityReclassifyReport> RunAsync(int sourceId, bool apply, bool revert)
    {
        await using var db = sql.CreateContext();
        var clock = new TestClock(Now);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(1);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(1, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 1 }.Permission(CreateSourceEntityHandler.Permission).Build());
        var connections = Substitute.For<IDataSourceStore>();
        var connection = await db.DataSources.AsNoTracking().SingleAsync(s => s.Id == sourceId);
        connections.FindAsync(sourceId, Arg.Any<CancellationToken>()).Returns(connection);
        var catalog = Substitute.For<ISourceCatalogReader>();
        catalog.AttributesAsync(sourceId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        catalog.BrowseAsync(sourceId, null, Arg.Any<CancellationToken>()).Returns(
        [
            new SourceEntityDescriptor("Tank", "Tank", null, null, null, Kind: SourceCatalogKinds.ElementTemplate),
            new SourceEntityDescriptor("Pump1", "Pump1", @"\\AF\Test\Pump1", null, null),
        ]);

        return await new ReclassifySourceEntitiesHandler(
                new CollectionStore(db, clock), connections, access, user, new UnitOfWork(db), new AuditWriter(db), clock, catalog,
                new SourceCatalogPolicy(TimeSpan.FromSeconds(30)))
            .HandleAsync(sourceId, apply, revert, CancellationToken.None);
    }

    /// <summary>A connection as the migration left it: everything but the template is an element.</summary>
    private async Task<(int SourceId, List<string> Rows)> ArrangeAsync()
    {
        var code = $"RCL_{Guid.NewGuid():N}"[..20];
        int sourceId;
        await using (var db = sql.CreateContext())
        {
            var source = new DataSource(
                EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), ExternalTransport.PiSqlClient,
                "Server=test", "DataSource." + code);
            db.DataSources.Add(source);
            await db.SaveChangesAsync();
            sourceId = source.Id;
            db.SourceEntities.AddRange(
                new SourceEntity(sourceId, "Pump1", RegistrySourceKind.External),
                new SourceEntity(sourceId, "Pump1|Flow", RegistrySourceKind.External),
                new SourceEntity(sourceId, "Valve9|Flow", RegistrySourceKind.External),
                new SourceEntity(sourceId, "Tank", RegistrySourceKind.External, SourceEntityKind.ElementTemplate),
                new SourceEntity(sourceId, "Tank|Level", RegistrySourceKind.External));
            await db.SaveChangesAsync();
        }

        return (sourceId, await RowsAsync(sourceId));
    }
}
