// tests/Ecr.Infrastructure.Tests/Persistence/CanReadDocumentsBatchTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Security;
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

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The decision about reading several documents: the same answers as one by one, and the number of commands doesn't grow with the
/// number of documents, also for documents that no project role opens (but for assignments of a single period, which ask for the version
/// of their period one by one).
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "source-month-names")]
public sealed class CanReadDocumentsBatchTests(SqlServerFixture sql) : IDisposable
{
    private static readonly AsyncLocal<bool> Measuring = new();
    private readonly MemoryCache memory = new(new MemoryCacheOptions());

    /// <summary>Why the person may or may not open the document.</summary>
    public enum Way
    {
        ProjectGrant,
        Assignment,
        AssignmentOfPersonWithoutRights,
        Nothing,
        DeputyOfItsSheet,
        DeputyOfAnotherSheet,
        ExpiredAssignment,
        AssignmentInDeniedProject,
        AssignmentOfOnePeriod,
    }

    public void Dispose() => memory.Dispose();

    [Fact]
    public async Task Answers_as_one_by_one()
    {
        var ways = Enum.GetValues<Way>();
        var (reader, documents) = await ArrangeAsync(ways);
        try
        {
            await using var db = sql.CreateContext();
            var service = Service(db);
            var profile = await service.BuildProfileAsync(reader, CancellationToken.None);
            const long Missing = long.MaxValue - 7;

            var together = await service.CanReadDocumentsAsync(
                profile, [.. documents.Select(d => d.DocumentId), documents[0].DocumentId, Missing], CancellationToken.None);

            Assert.False(together.ContainsKey(Missing));
            Assert.Equal(
                [true, true, false, false, true, false, false, false, true],
                documents.Select(d => together[d.DocumentId].IsAllowed));
            foreach (var document in documents)
            {
                var single = await service.CanReadDocumentAsync(profile, document.DocumentId, CancellationToken.None);
                Assert.Equal((single.IsAllowed, single.Reason), (together[document.DocumentId].IsAllowed, together[document.DocumentId].Reason));
            }
        }
        finally
        {
            await CleanAsync(documents);
        }
    }

    /// <summary>One document and many people: the same answers as one by one, and as many commands for eleven people as for two.</summary>
    [Theory]
    [InlineData(Way.ProjectGrant, true)]
    [InlineData(Way.Assignment, true)]
    [InlineData(Way.AssignmentOfPersonWithoutRights, false)]
    [InlineData(Way.ExpiredAssignment, false)]
    [InlineData(Way.AssignmentInDeniedProject, false)]
    [InlineData(Way.DeputyOfItsSheet, true)]
    [InlineData(Way.DeputyOfAnotherSheet, false)]
    [InlineData(Way.Nothing, false)]
    public async Task One_document_and_many_people_are_answered_as_one_by_one(Way way, bool opens)
    {
        // The assignment in the second document keeps the profile of the reader on the long way.
        var (reader, documents) = await ArrangeAsync([way, Way.Assignment]);
        try
        {
            await using var db = sql.CreateContext();
            var service = Service(db);
            var document = documents[0].DocumentId;
            var known = await service.BuildProfileAsync(reader, CancellationToken.None);
            var nobody = await service.BuildProfileAsync(await UserAsync(db), CancellationToken.None);
            AccessProfile[] two = [nobody, known];
            AccessProfile[] eleven = [nobody, .. Enumerable.Repeat(known, 10)];
            _ = await service.CanReadDocumentOfManyAsync(two, document, CancellationToken.None);   // the caches of the profiles

            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value);
            var (few, ofTwo) = await AskAsync(two);
            var (many, ofEleven) = await AskAsync(eleven);

            Assert.Equal([false, opens], few.Select(d => d.IsAllowed));
            Assert.Equal([false, .. Enumerable.Repeat(opens, 10)], many.Select(d => d.IsAllowed));
            Assert.True(ofTwo is > 0 and <= 8, $"two people: {ofTwo} commands");
            Assert.True(ofEleven == ofTwo, $"two people: {ofTwo} commands, eleven: {ofEleven}");
            for (var i = 0; i < two.Length; i++)
            {
                var single = await service.CanReadDocumentAsync(two[i], document, CancellationToken.None);
                Assert.Equal((single.IsAllowed, single.Reason), (few[i].IsAllowed, few[i].Reason));
            }

            async Task<(IReadOnlyList<EditDecision> Decisions, int Commands)> AskAsync(AccessProfile[] asked)
            {
                counter.Tally.Reset();
                Measuring.Value = true;
                try
                {
                    var decisions = await service.CanReadDocumentOfManyAsync(asked, document, CancellationToken.None);
                    return (decisions, counter.Tally.Snapshot().Total);
                }
                finally
                {
                    Measuring.Value = false;
                }
            }
        }
        finally
        {
            await CleanAsync(documents);
        }
    }

    /// <summary>What many people see of one document: the same as asked one by one, and as many commands for eleven people as for two.</summary>
    [Theory]
    [InlineData(Way.ProjectGrant, true)]
    [InlineData(Way.Assignment, true)]
    [InlineData(Way.AssignmentOfPersonWithoutRights, false)]
    [InlineData(Way.ExpiredAssignment, false)]
    [InlineData(Way.AssignmentInDeniedProject, false)]
    [InlineData(Way.DeputyOfItsSheet, true)]
    [InlineData(Way.DeputyOfAnotherSheet, false)]
    public async Task What_many_people_see_of_a_document_is_answered_as_one_by_one(Way way, bool seesSheet)
    {
        var (reader, documents) = await ArrangeAsync([way, Way.Assignment]);
        try
        {
            await using var db = sql.CreateContext();
            var service = Service(db);
            var document = documents[0];
            var known = await service.BuildProfileAsync(reader, CancellationToken.None);
            var nobody = await service.BuildProfileAsync(await UserAsync(db), CancellationToken.None);
            AccessProfile[] two = [nobody, known];
            AccessProfile[] eleven = [nobody, .. Enumerable.Repeat(known, 10)];
            _ = await service.ReadScopeOfManyAsync(two, document.DocumentId, CancellationToken.None);   // the caches of the profiles

            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value);
            var (few, ofTwo) = await AskAsync(two);
            var (many, ofEleven) = await AskAsync(eleven);

            Assert.True(ofTwo is > 0 and <= 8, $"two people: {ofTwo} commands");
            Assert.True(ofEleven == ofTwo, $"two people: {ofTwo} commands, eleven: {ofEleven}");
            Assert.Equal([false, .. Enumerable.Repeat(seesSheet, 10)], many.Select(Sees));
            for (var i = 0; i < two.Length; i++)
            {
                var single = await service.ReadScopeAsync(two[i], document.DocumentId, CancellationToken.None);
                Assert.Equal((Sees(single), single.HasParticipation), (Sees(few[i]), few[i].HasParticipation));
            }

            bool Sees(DocumentReadScope scope) => scope.InPeriod(document.PeriodKey).CanReadSheet(document.SheetDefId);

            async Task<(IReadOnlyList<DocumentReadScope> Scopes, int Commands)> AskAsync(AccessProfile[] asked)
            {
                counter.Tally.Reset();
                Measuring.Value = true;
                try
                {
                    var scopes = await service.ReadScopeOfManyAsync(asked, document.DocumentId, CancellationToken.None);
                    return (scopes, counter.Tally.Snapshot().Total);
                }
                finally
                {
                    Measuring.Value = false;
                }
            }
        }
        finally
        {
            await CleanAsync(documents);
        }
    }

    /// <summary>
    /// A request asks for the limits of its document for every table it writes: they are worked out once, and anew as soon as anything they are made from
    /// is another one - the person, the document, its owner, the assignment - within the same request too.
    /// </summary>
    [Fact]
    public async Task The_limits_of_a_document_are_worked_out_once_until_something_changes()
    {
        var (reader, documents) = await ArrangeAsync([Way.Assignment, Way.ProjectGrant]);
        try
        {
            await using var db = sql.CreateContext();
            var service = Service(db);
            var (assigned, other) = (documents[0].DocumentId, documents[1].DocumentId);
            var profile = await service.BuildProfileAsync(reader, CancellationToken.None);
            var nobody = await service.BuildProfileAsync(await UserAsync(db), CancellationToken.None);
            Task<DocumentReadScope> AskAsync(AccessProfile who, long document) => service.ReadScopeAsync(who, document, CancellationToken.None);

            var first = await AskAsync(profile, assigned);
            for (var table = 0; table < 90; table++)
            {
                Assert.Same(first, await AskAsync(profile, assigned));
            }

            Assert.True(first.HasParticipation);
            Assert.False((await AskAsync(nobody, assigned)).HasParticipation);
            Assert.NotEqual(first.ProjectId, (await AskAsync(profile, other)).ProjectId);

            var before = await AskAsync(profile, assigned);
            await db.Documents.Where(d => d.Id == assigned).ExecuteUpdateAsync(d => d.SetProperty(x => x.CreatedByUserId, reader));
            var owned = await AskAsync(profile, assigned);
            Assert.NotSame(before, owned);

            await db.EditAssignments.Where(a => a.DocumentId == assigned).ExecuteUpdateAsync(a => a.SetProperty(x => x.ExpiresAt, DateTime.UtcNow.AddHours(-1)));
            Assert.False((await AskAsync(profile, assigned)).HasParticipation);

            // Another request keeps nothing of this one.
            await using var later = sql.CreateContext();
            Assert.NotSame(owned, await Service(later).ReadScopeAsync(profile, assigned, CancellationToken.None));
        }
        finally
        {
            await CleanAsync(documents);
        }
    }

    /// <summary>Two people without assignments ask one after the other for the same document, and the first one again after a change of the role.</summary>
    [Fact]
    public async Task The_limits_follow_the_profile_alone()
    {
        var (reader, documents) = await ArrangeAsync([Way.ProjectGrant]);
        var document = documents[0];
        await using var db = sql.CreateContext();
        var service = Service(db);
        var profile = await service.BuildProfileAsync(reader, CancellationToken.None);
        var nobody = await service.BuildProfileAsync(await UserAsync(db), CancellationToken.None);

        var first = await service.ReadScopeAsync(profile, document.DocumentId, CancellationToken.None);
        var second = await service.ReadScopeAsync(nobody, document.DocumentId, CancellationToken.None);

        Assert.Equal((true, false), (first.CanReadSheet(document.SheetDefId), second.CanReadSheet(document.SheetDefId)));
        AssertSameBasis(first, second);

        first = await service.ReadScopeAsync(profile, document.DocumentId, CancellationToken.None);
        await db.ResourceGrants.Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == document.ProjectId).ExecuteDeleteAsync();
        using var empty = new MemoryCache(new MemoryCacheOptions());
        var changed = await new AccessDecisionService(
                db, new MetadataCache(memory, db), new AccessProfileCache(empty), new TestClock(DateTime.UtcNow), Substitute.For<ICurrentUser>(), new WorkflowStore(db))
            .BuildProfileAsync(reader, CancellationToken.None);
        second = await service.ReadScopeAsync(changed, document.DocumentId, CancellationToken.None);

        Assert.Equal((true, false), (first.CanReadSheet(document.SheetDefId), second.CanReadSheet(document.SheetDefId)));
        AssertSameBasis(first, second);
    }

    /// <summary>Two documents of one structure, one owner and no assignments, in two projects.</summary>
    [Fact]
    public async Task The_limits_follow_the_project_alone()
    {
        var (reader, documents) = await ArrangeAsync([Way.ProjectGrant, Way.Nothing]);
        var (document, other) = (documents[0], documents[1]);
        await using var db = sql.CreateContext();
        await db.Projects.Where(p => p.Id == other.ProjectId).ExecuteUpdateAsync(p => p.SetProperty(x => x.TemplateVersionId, document.TemplateVersionId));
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT {other.ProjectId}, N'SAME-STRUCTURE', CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId FROM doc.Document WHERE Id = {document.DocumentId};
            """);
        var there = await db.Documents.Where(d => d.ProjectId == other.ProjectId && d.BusinessKey == "SAME-STRUCTURE").Select(d => d.Id).SingleAsync();
        var service = Service(db);
        var profile = await service.BuildProfileAsync(reader, CancellationToken.None);

        var first = await service.ReadScopeAsync(profile, document.DocumentId, CancellationToken.None);
        var second = await service.ReadScopeAsync(profile, there, CancellationToken.None);

        Assert.Equal((document.ProjectId, other.ProjectId), (first.ProjectId, second.ProjectId));
        Assert.Equal((true, false), (first.CanReadSheet(document.SheetDefId), second.CanReadSheet(document.SheetDefId)));
        Assert.Same(first.Snapshot, second.Snapshot);
        Assert.Equal((false, false), (first.HasParticipation, second.HasParticipation));
    }

    /// <summary>Two documents of one project, one structure and one owner: each has limits of its own that name it.</summary>
    [Fact]
    [Trait("Requirement", "F384")]
    public async Task The_limits_follow_the_document_alone()
    {
        var (reader, documents) = await ArrangeAsync([Way.ProjectGrant]);
        var document = documents[0];
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT ProjectId, N'SAME-PROJECT', CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId FROM doc.Document WHERE Id = {document.DocumentId};
            """);
        var next = await db.Documents.Where(d => d.ProjectId == document.ProjectId && d.BusinessKey == "SAME-PROJECT").Select(d => d.Id).SingleAsync();
        var service = Service(db);
        var profile = await service.BuildProfileAsync(reader, CancellationToken.None);

        var first = await service.ReadScopeAsync(profile, document.DocumentId, CancellationToken.None);
        var second = await service.ReadScopeAsync(profile, next, CancellationToken.None);
        var ofMany = await service.ReadScopeOfManyAsync([profile], next, CancellationToken.None);

        Assert.Equal((document.DocumentId, next, next), (first.DocumentId, second.DocumentId, ofMany[0].DocumentId));
        Assert.Equal(first.OwnerUserId, second.OwnerUserId);
        Assert.Same(first.Snapshot, second.Snapshot);
        Assert.Same(second, await service.ReadScopeAsync(profile, next, CancellationToken.None));
    }

    /// <summary>The later months of the project go over to another version within the request.</summary>
    [Fact]
    public async Task The_limits_follow_the_structure_alone()
    {
        var (reader, documents) = await ArrangeAsync([Way.ProjectGrant]);
        var document = documents[0];
        await using var db = sql.CreateContext();
        var service = Service(db);
        var profile = await service.BuildProfileAsync(reader, CancellationToken.None);
        var first = await service.ReadScopeAsync(profile, document.DocumentId, CancellationToken.None);

        var version = await new TemplateVersionStore(db).CloneAsync(
            document.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, DateTime.UtcNow, CancellationToken.None);
        if (!await db.ProjectTemplateVersions.AnyAsync(v => v.ProjectId == document.ProjectId))
        {
            db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(document.ProjectId, document.TemplateId, document.PeriodKey.Value, document.TemplateVersionId));
        }

        db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(document.ProjectId, document.TemplateId, document.PeriodKey.Value + 1, version));
        await db.SaveChangesAsync();
        var sheet = await db.SheetDefs.Where(s => s.TemplateVersionId == version).Select(s => s.Id).SingleAsync();

        var second = await service.ReadScopeAsync(profile, document.DocumentId, CancellationToken.None);

        Assert.Equal((null, document.SheetCode), (first.SheetCodeOf(sheet), second.SheetCodeOf(sheet)));
        Assert.Equal(first.ProjectId, second.ProjectId);
        Assert.Equal((false, false), (first.HasParticipation, second.HasParticipation));
    }

    /// <summary>The project, the structure and the assignments are the same ones: the limits differ for the person alone.</summary>
    private static void AssertSameBasis(DocumentReadScope first, DocumentReadScope second)
    {
        Assert.Equal(first.ProjectId, second.ProjectId);
        Assert.Same(first.Snapshot, second.Snapshot);
        Assert.Equal((false, false), (first.HasParticipation, second.HasParticipation));
    }

    [Fact]
    public async Task A_person_without_roles_reads_none_and_an_empty_list_asks_nothing()
    {
        var (_, documents) = await ArrangeAsync([Way.ProjectGrant, Way.Nothing]);
        await using var db = sql.CreateContext();
        var service = Service(db);
        var nobody = await service.BuildProfileAsync(await UserAsync(db), CancellationToken.None);

        var decisions = await service.CanReadDocumentsAsync(nobody, [.. documents.Select(d => d.DocumentId)], CancellationToken.None);

        Assert.Equal(2, decisions.Count);
        foreach (var document in documents)
        {
            var single = await service.CanReadDocumentAsync(nobody, document.DocumentId, CancellationToken.None);
            Assert.False(single.IsAllowed);
            Assert.Equal((single.IsAllowed, single.Reason), (decisions[document.DocumentId].IsAllowed, decisions[document.DocumentId].Reason));
        }

        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value);
        Measuring.Value = true;
        try
        {
            Assert.Empty(await service.CanReadDocumentsAsync(nobody, [], CancellationToken.None));
        }
        finally
        {
            Measuring.Value = false;
        }

        Assert.Equal(0, counter.Tally.Snapshot().Total);
    }

    /// <summary>More documents than a statement has parameters (2,100), in each of the three questions.</summary>
    [Fact]
    public async Task Answers_for_2500_documents_of_a_kind()
    {
        const int Many = 2_500;
        var (reader, documents) = await ArrangeAsync([Way.DeputyOfItsSheet, Way.Nothing, Way.Assignment]);
        try
        {
            await using var db = sql.CreateContext();
            var (scoped, closed, assigned) = (documents[0], documents[1], documents[2]);
            foreach (var document in new[] { scoped, closed })
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                    SELECT d.ProjectId, CONCAT(N'MANY-', n.n), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
                      FROM doc.Document d
                      CROSS JOIN (SELECT TOP ({Many}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns) n
                     WHERE d.Id = {document.DocumentId};
                    INSERT doc.DocumentSheet (DocumentId, SheetDefId)
                    SELECT Id, {document.SheetDefId} FROM doc.Document WHERE ProjectId = {document.ProjectId} AND BusinessKey LIKE N'MANY-%';
                    """);
            }

            var ids = await db.Documents.Where(d => d.ProjectId == scoped.ProjectId || d.ProjectId == closed.ProjectId || d.Id == assigned.DocumentId)
                .Select(d => new { d.Id, d.ProjectId }).ToListAsync();
            var service = Service(db);
            var profile = await service.BuildProfileAsync(reader, CancellationToken.None);

            var decisions = await service.CanReadDocumentsAsync(profile, [.. ids.Select(d => d.Id)], CancellationToken.None);

            Assert.Equal((2 * (Many + 1)) + 1, decisions.Count);
            Assert.All(ids, d => Assert.Equal(d.ProjectId != closed.ProjectId, decisions[d.Id].IsAllowed));
        }
        finally
        {
            await CleanAsync(documents);
        }
    }

    [Theory]
    [InlineData(Way.Assignment)]
    [InlineData(Way.DeputyOfItsSheet)]
    [InlineData(Way.Nothing)]
    public async Task One_and_ten_documents_take_the_same_number_of_commands(Way way)
    {
        // The first two keep the profile on the long way: an assignment and a narrowed role exist in every case.
        var (reader, documents) = await ArrangeAsync([Way.Assignment, Way.DeputyOfItsSheet, .. Enumerable.Repeat(way, 10)]);
        try
        {
            await using var db = sql.CreateContext();
            var service = Service(db);
            var profile = await service.BuildProfileAsync(reader, CancellationToken.None);
            long[] ids = [.. documents.Skip(2).Select(d => d.DocumentId)];
            _ = await service.CanReadDocumentsAsync(profile, ids, CancellationToken.None);   // the caches of the profiles

            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value);
            var one = await CountAsync(ids[..1]);
            var ten = await CountAsync(ids);

            Assert.True(one is > 0 and <= 8, $"one document: {one} commands");
            Assert.True(ten == one, $"one document: {one} commands, ten: {ten}");

            async Task<int> CountAsync(long[] asked)
            {
                counter.Tally.Reset();
                Measuring.Value = true;
                try
                {
                    Assert.Equal(asked.Length, (await service.CanReadDocumentsAsync(profile, asked, CancellationToken.None))
                        .Count(d => d.Value.IsAllowed == (way != Way.Nothing)));
                }
                finally
                {
                    Measuring.Value = false;
                }

                return counter.Tally.Snapshot().Total;
            }
        }
        finally
        {
            await CleanAsync(documents);
        }
    }

    /// <summary>
    /// A source document is named to who may view it: by a role in its project or by an assignment in the document. The answer is that of the document
    /// itself, for one document as for all of them.
    /// </summary>
    [Fact]
    public async Task A_source_is_named_to_who_may_view_the_document()
    {
        var ways = Enum.GetValues<Way>();
        var (reader, documents) = await ArrangeAsync(ways, permission: "Document.Export");
        try
        {
            await using var db = sql.CreateContext();
            var service = Service(db);
            var profile = await service.BuildProfileAsync(reader, CancellationToken.None);
            long[] ids = [.. documents.Select(d => d.DocumentId)];

            var named = await SourceDocumentNames.OfAsync(service, profile, ids, CancellationToken.None);

            Way[] viewed = [Way.Assignment, Way.DeputyOfItsSheet, Way.AssignmentOfOnePeriod];
            Assert.Equal(viewed, ways.Where((_, i) => named.Contains(ids[i])));
            var one = SourceDocumentNames.For(service, profile);
            foreach (var id in ids)
            {
                Assert.Equal(named.Contains(id), await one(id, CancellationToken.None));
                Assert.Equal(named.Contains(id), await OpensAsync(id));
            }

            async Task<bool> OpensAsync(long id)
            {
                try
                {
                    await DocumentVisibility.RequireVisibleAsync(service, profile, id, "Document.View", CancellationToken.None);
                    return true;
                }
                catch (Exception e) when (e is NotFoundException or AccessDeniedException)
                {
                    return false;
                }
            }
        }
        finally
        {
            await CleanAsync(documents);
        }
    }

    /// <summary>The names of ten sources cost the commands of one, and a role with the right in all projects costs none more than the reading.</summary>
    [Theory]
    [InlineData(Way.ProjectGrant, "Document.Export", 0, 8)]
    [InlineData(Way.Assignment, "Document.Export", 10, 12)]
    [InlineData(Way.ProjectGrant, "Document.View", 10, 1)]
    public async Task The_names_of_one_and_of_ten_sources_take_the_same_number_of_commands(Way way, string permission, int named, int most)
    {
        var (reader, documents) = await ArrangeAsync([Way.Assignment, .. Enumerable.Repeat(way, 10)], permission);
        try
        {
            await using var db = sql.CreateContext();
            var service = Service(db);
            var profile = await service.BuildProfileAsync(reader, CancellationToken.None);
            long[] ids = [.. documents.Skip(1).Select(d => d.DocumentId)];
            _ = await SourceDocumentNames.OfAsync(service, profile, ids, CancellationToken.None);   // the caches of the profiles

            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value);
            var one = await CountAsync(ids[..1], Math.Min(named, 1));
            var ten = await CountAsync(ids, named);

            Assert.True(one is > 0 && one <= most, $"one document: {one} commands");
            Assert.True(ten == one, $"one document: {one} commands, ten: {ten}");

            // A check names one source: with ten of them around the reader the question about it costs what it costs with one, and a second one nothing.
            var (single, alone) = await ArrangeAsync([Way.Assignment, way], permission);
            documents.AddRange(alone);   // cleaned with the others
            var other = await service.BuildProfileAsync(single, CancellationToken.None);
            _ = await AskOneAsync(profile, ids[0], times: 1);
            _ = await AskOneAsync(other, alone[1].DocumentId, times: 1);
            var amongTen = await AskOneAsync(profile, ids[0], times: 1);
            Assert.InRange(amongTen, 1, most);
            Assert.Equal(await AskOneAsync(other, alone[1].DocumentId, times: 1), amongTen);
            Assert.Equal(amongTen, await AskOneAsync(profile, ids[0], times: 2));

            async Task<int> AskOneAsync(AccessProfile who, long document, int times)
            {
                var ask = SourceDocumentNames.For(service, who);
                counter.Tally.Reset();
                Measuring.Value = true;
                try
                {
                    for (var i = 0; i < times; i++)
                    {
                        Assert.Equal(named > 0, await ask(document, CancellationToken.None));
                    }
                }
                finally
                {
                    Measuring.Value = false;
                }

                return counter.Tally.Snapshot().Total;
            }

            async Task<int> CountAsync(long[] asked, int expected)
            {
                counter.Tally.Reset();
                Measuring.Value = true;
                try
                {
                    Assert.Equal(expected, (await SourceDocumentNames.OfAsync(service, profile, asked, CancellationToken.None)).Count);
                }
                finally
                {
                    Measuring.Value = false;
                }

                return counter.Tally.Snapshot().Total;
            }
        }
        finally
        {
            await CleanAsync(documents);
        }
    }

    private AccessDecisionService Service(EcrDbContext db) => new(
        db, new MetadataCache(memory, db), new AccessProfileCache(memory), new TestClock(DateTime.UtcNow), Substitute.For<ICurrentUser>(),
        new WorkflowStore(db));

    /// <summary>One document in a project of its own for every way.</summary>
    private async Task<(int Reader, List<TestDocument> Documents)> ArrangeAsync(IReadOnlyList<Way> ways, string permission = "Document.View")
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var now = DateTime.UtcNow;
        await using var db = builder.CreateContext();
        var reader = await UserAsync(db);
        var manager = await UserAsync(db);
        var former = await UserAsync(db);
        var viewer = await RoleAsync(db, permission);
        var managers = await RoleAsync(db, "Document.View");
        db.RoleAssignments.AddRange(new RoleAssignment(viewer, reader, null), new RoleAssignment(managers, manager, null));
        await db.SaveChangesAsync();

        var documents = new List<TestDocument>();
        foreach (var way in ways)
        {
            var document = await builder.BuildAsync(columnCount: 1, rowCount: 1);
            documents.Add(document);
            db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
            switch (way)
            {
                case Way.ProjectGrant:
                    db.ResourceGrants.Add(new ResourceGrant(viewer, ResourceKind.Project, document.ProjectId, GrantLevel.Read));
                    break;
                case Way.Assignment or Way.AssignmentOfPersonWithoutRights or Way.ExpiredAssignment or Way.AssignmentInDeniedProject
                    or Way.AssignmentOfOnePeriod:
                    db.ResourceGrants.Add(new ResourceGrant(managers, ResourceKind.Project, document.ProjectId, GrantLevel.Manage));
                    var giver = way == Way.AssignmentOfPersonWithoutRights ? former : manager;
                    var given = way == Way.ExpiredAssignment ? now.AddDays(-2) : now;
                    var assignment = new EditAssignment(
                        document.DocumentId, EditAssignmentSlice.Create(
                            document.SheetCode, tableCode: null, monthNumber: null,
                            periodKey: way == Way.AssignmentOfOnePeriod ? document.PeriodKey.Value : null),
                        isExclusive: false, delegatedByUserId: giver, handoffId: Guid.NewGuid(), createdByUserId: giver, utcNow: given,
                        expiresAt: way == Way.ExpiredAssignment ? now.AddDays(-1) : null, level: GrantLevel.Write);
                    assignment.AddRecipient(reader, giver, given);
                    if (way == Way.AssignmentInDeniedProject)
                    {
                        db.ResourceGrants.Add(new ResourceGrant(viewer, ResourceKind.Project, document.ProjectId, GrantLevel.Read, isDeny: true));
                    }

                    new EditAssignmentStore(db).Add(assignment);
                    break;
                case Way.DeputyOfItsSheet or Way.DeputyOfAnotherSheet:
                    var deputy = await RoleAsync(db, "Document.View", "Document.ViewAll", "Document.ActAsDeputy");
                    db.ResourceGrants.Add(new ResourceGrant(deputy, ResourceKind.Project, document.ProjectId, GrantLevel.Submit));
                    var narrowed = new RoleAssignment(deputy, reader, null);
                    narrowed.SetScope(RoleAssignmentScope.Create(
                        [document.ProjectId], [way == Way.DeputyOfItsSheet ? document.SheetCode : "ANOTHER"]));
                    db.RoleAssignments.Add(narrowed);
                    await SetModeAsync(db, document, DocumentAccessMode.OwnerScoped);
                    break;
            }

            await db.SaveChangesAsync();
        }

        return (reader, documents);
    }

    private static async Task<int> UserAsync(EcrDbContext db)
    {
        var name = $"rdb_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword("not-a-real-hash");   // CK_User_Provider
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private static async Task<int> RoleAsync(EcrDbContext db, params string[] permissions)
    {
        var role = new Role(EcrCode.Create($"RDB_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Read batch" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role.Id, p)));
        await db.SaveChangesAsync();
        return role.Id;
    }

    private static Task<int> SetModeAsync(EcrDbContext db, TestDocument document, DocumentAccessMode mode)
        => db.Projects.Where(p => p.Id == document.ProjectId).ExecuteUpdateAsync(p => p.SetProperty(x => x.DocumentAccessMode, mode));

    /// <summary>Other tests of the shared database expect the usual mode.</summary>
    private async Task CleanAsync(List<TestDocument> documents)
    {
        await using var db = sql.CreateContext();
        foreach (var document in documents)
        {
            await SetModeAsync(db, document, default);
        }
    }
}
