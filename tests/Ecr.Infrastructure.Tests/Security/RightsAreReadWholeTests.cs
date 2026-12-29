using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// Role assignments are read whole. A profile used to take the newest 200, so an older role with a denial fell out and
/// the project it closes became open; the screens where rights are given stopped at 200 or 500 rows without a word.
/// </summary>
[Collection("SqlServer")]
public sealed class RightsAreReadWholeTests(SqlServerFixture sql) : IDisposable
{
    /// <summary>One above the largest of the former limits.</summary>
    private const int ManyRoles = 501;

    /// <summary>One above the former limit of people of a role.</summary>
    private const int ManyPeople = 201;

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly string _groupSid = $"S-1-5-21-{Random.Shared.Next(1, int.MaxValue)}-779-9004";
    private readonly int _project = Random.Shared.Next(1_000_000, int.MaxValue / 2);
    private readonly List<int> _roles = [];
    private readonly List<int> _people = [];

    /// <inheritdoc />
    public void Dispose() => _memory.Dispose();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task A_denial_of_the_oldest_role_holds_whatever_the_number_of_newer_roles()
    {
        try
        {
            await ArrangeRolesAsync();
            var person = _people[0];
            await AssignAllAsync(person, sid: null);
            await GrantAsync(_roles[0], GrantLevel.None, isDeny: true);
            await GrantAsync(_roles[^1], GrantLevel.Write, isDeny: false);

            await using var db = sql.CreateContext();
            var alone = await Service(db, person, []).BuildProfileAsync(person, CancellationToken.None);
            Assert.Equal(GrantLevel.None, alone.LevelFor(ResourceKind.Project, _project));

            using var otherNode = new MemoryCache(new MemoryCacheOptions());
            var together = await Service(db, person, [], otherNode).BuildProfilesAsync([person], CancellationToken.None);
            Assert.Equal(GrantLevel.None, together[person].LevelFor(ResourceKind.Project, _project));

            var sources = await new EffectiveAccessStore(db).ListSourcesAsync(
                person, [], ResourceKind.Project, _project, [], DateTime.UtcNow, CancellationToken.None);
            Assert.Contains(sources, s => s.RoleId == _roles[0]);

            var store = new UserStore(db);
            Assert.Equal(ManyRoles, (await store.ListUserRoleAssignmentsAsync(person, CancellationToken.None)).Count);
            Assert.Equal(ManyRoles, (await store.ListAssignmentsAsync(person, [], DateTime.UtcNow, CancellationToken.None)).Count);
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.15")]
    public async Task A_denial_added_to_the_oldest_role_of_a_group_reaches_a_cached_profile()
    {
        try
        {
            await ArrangeRolesAsync();
            var person = _people[0];
            await AssignAllAsync(userId: null, _groupSid);
            await GrantAsync(_roles[^1], GrantLevel.Write, isDeny: false);

            await using (var db = sql.CreateContext())
            {
                var before = await Service(db, person, [_groupSid]).BuildProfileAsync(person, CancellationToken.None);
                Assert.Equal(GrantLevel.Write, before.LevelFor(ResourceKind.Project, _project));
            }

            await GrantAsync(_roles[0], GrantLevel.None, isDeny: true);

            await using (var db = sql.CreateContext())
            {
                // The same cache: only the fingerprint of the group roles can tell that something has changed.
                var after = await Service(db, person, [_groupSid]).BuildProfileAsync(person, CancellationToken.None);
                Assert.Equal(GrantLevel.None, after.LevelFor(ResourceKind.Project, _project));

                // The group is seen by the diagnostics and by the check for a second assignment of the same role.
                var store = new UserStore(db);
                var traced = await store.ListGroupAssignmentsAsync(DateTime.UtcNow, CancellationToken.None);
                Assert.Equal(ManyRoles, traced.Count(a => a.PrincipalSid == _groupSid));
                var listed = await store.ListGroupRoleAssignmentsAsync(CancellationToken.None);
                Assert.Equal(_roles.Order(), listed.Where(a => a.PrincipalSid == _groupSid).Select(a => a.RoleId).Order());
            }
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.12")]
    public async Task Everybody_who_has_a_role_and_every_role_are_listed()
    {
        try
        {
            await ArrangeRolesAsync();
            await using (var setup = sql.CreateContext())
            {
                setup.RoleAssignments.AddRange(_people.Select(p => new RoleAssignment(_roles[0], p, principalSid: null)));
                await setup.SaveChangesAsync(CancellationToken.None);
            }

            await using var db = sql.CreateContext();
            var store = new UserStore(db);

            var carriers = await store.ListRoleCarriersAsync(_roles[0], DateTime.UtcNow, CancellationToken.None);
            Assert.Equal(_people.Order(), carriers.Users.Select(u => u.UserId).Order());

            var roles = await store.ListRolesAsync(CancellationToken.None);
            Assert.Empty(_roles.Except(roles.Select(r => r.Id)));
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.6")]
    public void A_list_above_its_limit_is_refused_with_its_name_and_the_number()
    {
        const string Key = "err.ECR-REQ-0422.rolesOverLimit";
        Assert.Equal([1, 2], ReadLimit.Whole([1, 2], 2, "roles", Key));

        // A refusal with a text of its own reaches the screen; any other exception would be a general error there.
        var refused = Assert.Throws<BusinessRuleException>(() => ReadLimit.Whole([1, 2, 3], 2, "roles", Key));
        Assert.Contains("roles", refused.Message, StringComparison.Ordinal);
        Assert.Equal(Key, refused.Details!["messageKey"]);
        Assert.Equal("2", refused.Details["limit"]);
    }

    /// <summary>
    /// The export and the search hide the tables this scope names. A table of the version number 202 was not in it, so a
    /// denied one was shown.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task A_denied_table_of_any_version_of_the_project_is_hidden()
    {
        const int OtherVersions = 201;
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        SheetDef lastSheet;
        int lastVersion;
        int renamedColumn;
        await using (var setup = sql.CreateContext())
        {
            var versions = Enumerable.Range(1, OtherVersions)
                .Select(i => new TemplateVersion(doc.TemplateId, $"W{i.ToString(CultureInfo.InvariantCulture)}", 1, DateTime.UtcNow))
                .ToList();
            setup.TemplateVersions.AddRange(versions);
            await setup.SaveChangesAsync(CancellationToken.None);
            lastVersion = versions.Max(v => v.Id);
            setup.ProjectTemplateVersions.AddRange(versions.Select((v, i) =>
                new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, ((2000 + (i / 12)) * 100) + (i % 12) + 1, v.Id)));

            lastSheet = new SheetDef(lastVersion, EcrCode.Create("WHOLE_SHEET"), Name("Whole"), 1);
            setup.SheetDefs.Add(lastSheet);
            await setup.SaveChangesAsync(CancellationToken.None);
            var table = new TableDef(lastSheet.Id, EcrCode.Create("WHOLE_TABLE"), Name("Whole"), 1, TableLayoutKind.Static, TableRowMode.Dynamic);
            setup.TableDefs.Add(table);
            await setup.SaveChangesAsync(CancellationToken.None);

            // A move of the project renamed the table of the document to this one.
            var column = new ColumnDef(table.Id, EcrCode.Create("WHOLE_COLUMN"), Name("Whole"), 1, CellDataType.Decimal);
            setup.ColumnDefs.Add(column);
            await setup.SaveChangesAsync(CancellationToken.None);
            renamedColumn = column.Id;
            setup.ColumnRenames.Add(new ColumnRename(doc.ColumnDefIds[0], column.Id));
            setup.ColumnRenameProjects.Add(new ColumnRenameProject(doc.ColumnDefIds[0], column.Id, doc.ProjectId));
            await setup.SaveChangesAsync(CancellationToken.None);
        }

        await using var db = sql.CreateContext();
        lastSheet = await db.SheetDefs.AsNoTracking().Include(s => s.Tables).ThenInclude(t => t.Columns).SingleAsync(s => s.Id == lastSheet.Id);
        var denied = lastSheet.Tables.Single().Id;

        var role = new Role(EcrCode.Create($"ZW{Guid.NewGuid():N}"[..12]), Name("Whole"));
        var person = User.CreateDomain($"zw.{Guid.NewGuid():N}"[..20], "Whole", $"S-1-5-21-{Guid.NewGuid():N}"[..40], DateTime.UtcNow);
        db.Roles.Add(role);
        db.Users.Add(person);
        await db.SaveChangesAsync(CancellationToken.None);
        db.RoleAssignments.Add(new RoleAssignment(role.Id, person.Id, principalSid: null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Read));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Table, denied, GrantLevel.None, isDeny: true));
        await db.SaveChangesAsync(CancellationToken.None);

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => new TemplateVersionSnapshot(
            call.ArgAt<int>(0), 0, call.ArgAt<int>(0) == lastVersion ? [lastSheet] : [],
            new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>()));

        var access = Service(db, person.Id, [], metadata: metadata);
        var profile = await access.BuildProfileAsync(person.Id, CancellationToken.None);
        var scope = await access.ReadScopeAsync(profile, doc.DocumentId, CancellationToken.None);

        Assert.Equal([denied], scope.HiddenTableIds());

        // The limits know the version of each month.
        var timeline = await db.ProjectTemplateVersions.AsNoTracking().Where(t => t.ProjectId == doc.ProjectId && t.TemplateId == doc.TemplateId)
            .OrderBy(t => t.FromPeriodKey).Select(t => new TimelineEntry(t.FromPeriodKey, t.TemplateVersionId)).ToListAsync(CancellationToken.None);
        Assert.Equal(timeline, scope.Snapshot.VersionsByMonth);

        // And which table and column of the other version it is.
        Assert.Equal(new[] { doc.TableDefId, denied }.Order(), scope.Snapshot.RenamedTables[denied].Order());
        Assert.Equal(new[] { doc.ColumnDefIds[0], renamedColumn }.Order(), scope.Snapshot.RenamedColumns[renamedColumn].Order());
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private async Task ArrangeRolesAsync()
    {
        await using var db = sql.CreateContext();
        var mark = $"{Guid.NewGuid():N}"[..8];
        var roles = Enumerable.Range(0, ManyRoles)
            .Select(i => new Role(EcrCode.Create($"ZW{mark}{i:D3}"), Name("Whole")))
            .ToList();
        var people = Enumerable.Range(0, ManyPeople)
            .Select(i => User.CreateDomain($"zw.{mark}.{i:D3}", "Whole", $"S-1-5-21-{mark}-{i}", DateTime.UtcNow))
            .ToList();
        db.Roles.AddRange(roles);
        db.Users.AddRange(people);
        await db.SaveChangesAsync(CancellationToken.None);

        _roles.AddRange(roles.Select(r => r.Id).Order());
        _people.AddRange(people.Select(p => p.Id).Order());
    }

    /// <summary>Every role in turn, the first one oldest: the limits cut the oldest assignments.</summary>
    private async Task AssignAllAsync(int? userId, string? sid)
    {
        await using var db = sql.CreateContext();
        db.RoleAssignments.Add(new RoleAssignment(_roles[0], userId, sid));
        await db.SaveChangesAsync(CancellationToken.None);
        db.RoleAssignments.AddRange(_roles.Skip(1).Select(r => new RoleAssignment(r, userId, sid)));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task GrantAsync(int roleId, GrantLevel level, bool isDeny)
    {
        await using var db = sql.CreateContext();
        db.ResourceGrants.Add(new ResourceGrant(roleId, ResourceKind.Project, _project, level, isDeny));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>The test database is shared: 501 roles left in it would change the lists other tests read.</summary>
    private async Task CleanUpAsync()
    {
        await using var db = sql.CreateContext();
        await db.RoleAssignments.Where(a => _roles.Contains(a.RoleId)).ExecuteDeleteAsync(CancellationToken.None);
        await db.ResourceGrants.Where(g => _roles.Contains(g.RoleId)).ExecuteDeleteAsync(CancellationToken.None);
        await db.Roles.Where(r => _roles.Contains(r.Id)).ExecuteDeleteAsync(CancellationToken.None);
        await db.Users.Where(u => _people.Contains(u.Id)).ExecuteDeleteAsync(CancellationToken.None);
    }

    private AccessDecisionService Service(EcrDbContext db, int userId, string[] groupSids, IMemoryCache? cache = null, IMetadataCache? metadata = null)
    {
        var session = Substitute.For<ICurrentUser>();
        session.UserId.Returns(userId);
        session.GroupSids.Returns(groupSids);
        return new AccessDecisionService(
            db,
            metadata ?? Substitute.For<IMetadataCache>(),
            new AccessProfileCache(cache ?? _memory),
            new TestClock(DateTime.UtcNow),
            session,
            Substitute.For<IWorkflowStore>());
    }
}
