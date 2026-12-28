// tests/Ecr.Application.Tests/Localization/ReadableNamesTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Application.Tests.Localization;

/// <summary>
/// J02, J04, J16: a message names a project, documents and a source entity by what they are called, and only to somebody who may see them.
/// </summary>
/// <remarks>
/// Mutations: the level of the project; either half of the condition of the list of documents; <c>IsAllowed</c>; the check of the integration
/// rights; the <c>catch</c>.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Finding", "J16")]
public sealed class ReadableNamesTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const string Key = "err.ECR-JOB-0409.projectMonthsDocuments";

    private readonly IThingNameStore _store = Substitute.For<IThingNameStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();

    private static readonly Dictionary<string, string> Parameters = new(StringComparer.Ordinal)
    {
        ["projectId"] = Project.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["documentIds"] = "12, 15 … (+3)",
        ["documentId"] = "12",
        ["sourceEntityId"] = "31",
        ["dataSourceId"] = "4",
    };

    public ReadableNamesTests()
    {
        _store.ProjectAsync(Project, Arg.Any<CancellationToken>()).Returns(Named("North field"));
        _store.DocumentsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, string> { [12] = "NF-A" });
        _store.SourceEntityAsync(31, Arg.Any<CancellationToken>()).Returns("Flare meter");
        _store.DataSourceAsync(4, Arg.Any<CancellationToken>()).Returns(Named("Historian"));
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), 12, Arg.Any<CancellationToken>()).Returns(EditDecision.Deny(EditDenyReason.NoGrant));
    }

    /// <summary>A document that is gone since keeps its number in the list, and the count of the others stays.</summary>
    [Fact]
    public async Task Who_sees_the_project_gets_its_name_and_the_keys_of_its_documents()
    {
        var names = await ReadAsync(Reader());

        Assert.Equal(["documentKeys", "projectName"], names.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("North field", "NF-A, 15 … (+3)"), (names["projectName"], names["documentKeys"]));
        await _store.Received(1).DocumentsAsync(Arg.Any<IReadOnlyCollection<long>>(), Project, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Who_does_not_see_the_project_gets_nothing_and_nothing_is_read()
    {
        var names = await ReadAsync(new AccessBuilder());

        Assert.Empty(names);
        Assert.Empty(_store.ReceivedCalls());
    }

    /// <summary>Whoever does not see every document of the project gets its name, not the documents.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Who_does_not_see_all_documents_gets_only_the_project(bool ownDocuments)
    {
        var reader = ownDocuments
            ? new AccessBuilder { OwnerScopedProjects = new HashSet<int> { Project } }
                .Grant(ResourceKind.Project, Project, GrantLevel.Read)
            : Reader().Deny(ResourceKind.Sheet, AccessBuilder.SheetId);

        Assert.Equal(["projectName"], (await ReadAsync(reader)).Keys);
    }

    [Fact]
    public async Task One_document_is_named_when_it_may_be_read()
    {
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), 12, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());

        Assert.Equal("NF-A", (await ReadAsync(new AccessBuilder())).GetValueOrDefault("documentKey"));
    }

    /// <summary>G01-E5: the number of a period is named only with the kind of the project, and only for who sees the document or the project.</summary>
    /// <remarks>Mutation: the condition of the document or the project taken out - the second half is red.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, "period")]
    [InlineData(true, "periods")]
    [InlineData(true, "months")]
    public async Task The_kind_of_the_period_is_given_with_the_document(bool sees, string parameter = "periodKey")
    {
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), 12, Arg.Any<CancellationToken>())
            .Returns(sees ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant));
        _store.PeriodKindAsync(null, 12, Arg.Any<CancellationToken>()).Returns(PeriodKind.Quarterly);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["documentId"] = "12", [parameter] = "202601" };

        var names = await new ReadableNames(_store, _access).OfAsync(new AccessBuilder().Build(), parameters, "en", CancellationToken.None);

        Assert.Equal(sees ? "Quarterly" : null, names.GetValueOrDefault("periodKind"));
    }

    /// <summary>G01-E5: a document that is gone does not take the name of its project along.</summary>
    [Fact]
    public async Task A_document_that_is_gone_leaves_the_name_of_the_project()
    {
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), 12, Arg.Any<CancellationToken>()).ThrowsAsync(new NotFoundException("ECR-DOC-0404", "gone"));

        Assert.Equal("North field", (await ReadAsync(Reader())).GetValueOrDefault("projectName"));
    }

    [Theory]
    [InlineData("Integration.View")]
    [InlineData("Integration.Manage")]
    public async Task A_source_is_named_to_who_may_see_the_sources(string permission)
    {
        var names = await ReadAsync(new AccessBuilder().Permission(permission));

        Assert.Equal(["dataSourceName", "sourceEntityName"], names.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("Historian", "Flare meter"), (names["dataSourceName"], names["sourceEntityName"]));
    }

    /// <summary>The refusal is read in any case: a name that could not be read is only missing.</summary>
    [Fact]
    public async Task A_failed_read_gives_no_name_and_no_fault()
    {
        _store.ProjectAsync(Project, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());

        Assert.Empty(await ReadAsync(Reader()));
    }

    /// <summary>The reason of a failed job as two readers get it: by names, and by numbers without a name anywhere.</summary>
    [Theory]
    [InlineData(true, "North field: NF-A, 15")]
    [InlineData(false, "1: 12, 15")]
    public async Task The_reason_of_a_failed_job_is_named_for_its_reader(bool sees, string expected)
    {
        var stored = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            Key, new Dictionary<string, string> { ["projectId"] = Parameters["projectId"], ["documentIds"] = "12, 15" }));
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.GetStatusAsync("j1", Arg.Any<CancellationToken>()).Returns(new JobStatus("j1", "Failed", 10, null, stored, CreatedByUserId: 7));
        _access.BuildProfileAsync(7, Arg.Any<CancellationToken>()).Returns((sees ? Reader() : new AccessBuilder()).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(7);
        user.Language.Returns("en");
        var catalog = new FakeUiStringCatalog();
        catalog.Add("en", Key, "{projectId}: {documentIds}");

        var status = await new GetJobStatusHandler(jobs, _access, user, catalog, names: new ReadableNames(_store, _access))
            .HandleAsync("j1", CancellationToken.None);

        Assert.Equal(expected.Replace("1: ", $"{Parameters["projectId"]}: ", StringComparison.Ordinal), status?.Error);
    }

    private static AccessBuilder Reader() => new AccessBuilder().Grant(ResourceKind.Project, Project, GrantLevel.Read);

    private static LocalizedText Named(string name) => new(new Dictionary<string, string> { ["en"] = name });

    private Task<IReadOnlyDictionary<string, string>> ReadAsync(AccessBuilder reader)
        => new ReadableNames(_store, _access).OfAsync(reader.Build(), Parameters, "en", CancellationToken.None);
}
