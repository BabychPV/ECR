// tests/Ecr.Infrastructure.Tests/Persistence/DocumentLockOrderDeadlockTests.Owner.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class DocumentLockOrderDeadlockTests
{
    /// <summary>
    /// The owner of a document is changed while its header is saved: the save takes the states of the sheets and then the row of the document,
    /// so the change of the owner takes them in the same order. The builder makes user 1 the owner.
    /// </summary>
    /// <remarks>Mutation: lock the document before the states in <c>TransferDocumentOwnerHandler</c> - red with 1205.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L1")]
    public async Task Change_of_the_owner_does_not_deadlock_with_a_save_of_the_header()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        int newOwner;
        await using (var arrange = CreateContext())
        {
            var name = $"owner_{Guid.NewGuid():N}"[..20];
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword("not-a-real-hash");
            arrange.Users.Add(user);
            await arrange.SaveChangesAsync();
            newOwner = user.Id;
        }

        var access = Substitute.For<IAccessDecisionService>();
        foreach (var userId in new[] { UserId, newOwner })
        {
            access.BuildProfileAsync(userId, Arg.Any<CancellationToken>()).Returns(
                new AccessBuilder { UserId = userId }
                    .Permission(ListDocumentsHandler.Permission)
                    .Grant(ResourceKind.Project, doc.ProjectId, GrantLevel.Write)
                    .Build());
        }

        await using var db = CreateContext();
        var handler = new TransferDocumentOwnerHandler(
            new EditAssignmentManagementStore(db), access, new UnitOfWork(db), new AuditWriter(db), User(), new FixedClock());

        var outcome = await RunScenarioAsync(
            doc, Contender.StatesThenDocument, () => handler.HandleAsync(doc.DocumentId, new TransferDocumentOwnerRequest(newOwner), CancellationToken.None));

        AssertNoDeadlock(outcome);
        Assert.Equal(newOwner, await ScalarAsync<int>($"SELECT CreatedByUserId FROM doc.Document WHERE Id = {doc.DocumentId}"));
    }
}
