using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>F421: one rule for the joins of every dataset, also of those that start from a table of a template or from a calculation.</summary>
[Trait("Requirement", "F421")]
public sealed class ReportDatasetJoinRuleTests
{
    private const int UserId = 7;
    private const int Open = 41;
    private const int Closed = 42;
    private static readonly byte[] Version = [1];
    private static readonly DatasetSourceSchema Schema =
        new("v", Exists: true, [new DatasetSourceColumn("Number", "nvarchar", ReportDatasetColumnKind.Text, false, false)]);

    private readonly IReportDatasetStore _store = Substitute.For<IReportDatasetStore>();
    private readonly IReportDatasetViewGenerator _views = Substitute.For<IReportDatasetViewGenerator>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ReportDatasetChecker _checker;
    private readonly AccessProfile _profile;

    public ReportDatasetJoinRuleTests()
    {
        _checker = new ReportDatasetChecker(_store, _views, new ReportDatasetLimits());
        _user.UserId.Returns(UserId);
        _profile = new AccessBuilder { UserId = UserId }.Permission(PreviewReportDatasetHandler.Permission).Permission(PublishReportDatasetHandler.Permission)
            .Permission(SaveReportDatasetHandler.Permission).Permission(ReportDatasetQueries.Permission).Permission("Registry.View")
            .Deny(ResourceKind.Registry, Closed).Build();
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(_profile);
        _store.IsArchivedAsync(5, Arg.Any<CancellationToken>()).Returns(false);
        _store.PermitTypeRegistriesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["OPEN"] = Open, ["CLOSED"] = Closed });
        _store.PermitTableRegistriesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new DatasetPermitTableRegistry("OPEN", "OPEN", Open), new DatasetPermitTableRegistry("OPEN", "CLOSED", Closed)]);
        _store.RegistryIdsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, int> { ["OPEN"] = Open, ["CLOSED"] = Closed });
        _store.CalcSubjectDetailsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new DatasetCalcSubjectDetail(new DatasetCalcSubject("FLOW", "Flow", true, null, null, null), [])]);
        _views.DescribeSourceAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ReportDatasetSourceShape>(), Arg.Any<CancellationToken>())
            .Returns(Schema);
        _views.DescribeCalcSubjectAsync("FLOW", Arg.Any<CancellationToken>()).Returns(Schema);
        _views.DescribeJoinAsync(Arg.Any<ReportDatasetJoinKind?>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Schema);
        _views.PreviewAsync(50, Version, 1, null, null, null, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new DatasetPreview([], []));
        _views.CheckJoinAsync(50, Version, 1, "other", Arg.Any<CancellationToken>()).Returns(new DatasetJoinCardinality(3, 2, 1));
    }

    /// <summary>The check, the preview, the count of a join and the publication say the same, and nothing of a closed one is described.</summary>
    [Theory]
    [InlineData(ReportDatasetSourceShape.Wide, ReportDatasetJoinKind.PermitHeader, "OPEN", null, true)]
    [InlineData(ReportDatasetSourceShape.Wide, ReportDatasetJoinKind.PermitHeader, "CLOSED", null, false)]
    [InlineData(ReportDatasetSourceShape.Wide, ReportDatasetJoinKind.PermitHeader, "NOPE", null, false)]
    [InlineData(ReportDatasetSourceShape.MonthRows, ReportDatasetJoinKind.PermitTable, "OPEN", "OPEN", true)]
    [InlineData(ReportDatasetSourceShape.MonthRows, ReportDatasetJoinKind.PermitTable, "OPEN", "CLOSED", false)]
    [InlineData(ReportDatasetSourceShape.PermitFact, ReportDatasetJoinKind.PermitTable, "OPEN", "NOPE", false)]
    [InlineData(ReportDatasetSourceShape.CalcSubject, ReportDatasetJoinKind.Registry, "OPEN", null, true)]
    [InlineData(ReportDatasetSourceShape.CalcSubject, ReportDatasetJoinKind.Registry, "CLOSED", null, false)]
    [InlineData(ReportDatasetSourceShape.Wide, ReportDatasetJoinKind.Registry, "NOPE", null, false)]
    public async Task A_join_is_asked_for_everywhere(ReportDatasetSourceShape shape, ReportDatasetJoinKind kind, string code, string? table, bool known)
    {
        var spec = Spec(shape, kind, new DatasetJoinTarget(PermitType: code, Table: table, Registry: code));
        Use(spec);

        var errors = (await _checker.CheckAsync(spec, null, _profile, CancellationToken.None)).Where(d => d.Level == DatasetDiagnosticLevel.Error).ToList();

        if (known)
        {
            Assert.Empty(errors);
            Assert.Empty((await PreviewAsync()).Rows);
            Assert.Equal(3, (await CountAsync()).SourceRows);
            return;
        }

        var said = Assert.Single(errors);
        Assert.Equal(("rds.check.joinTargetMissing", "other"), (said.MessageKey, Assert.Single(said.MessageParams!).Value));
        foreach (var refused in new Func<Task>[] { PreviewAsync, CountAsync, PublishAsync })
        {
            var refusal = await Assert.ThrowsAsync<BusinessRuleException>(refused);
            Assert.Equal(
                JsonSerializer.Serialize(said),
                JsonSerializer.Serialize(Assert.Single((IReadOnlyList<DatasetDiagnostic>)refusal.Details!["diagnostics"]!)));
        }

        await _views.DidNotReceiveWithAnyArgs().DescribeJoinAsync(default, default!, default, default);
        await _views.DidNotReceiveWithAnyArgs().PreviewAsync(default, default, default, default, default, default, default, default);
        await _views.DidNotReceiveWithAnyArgs().CheckJoinAsync(default, default, default, default!, default);
        await _store.DidNotReceiveWithAnyArgs().PublishDraftAsync(default, default!, default, default!, default, default);
    }

    /// <summary>Another table of the template is no permit and no registry: it is not asked for.</summary>
    [Fact]
    public async Task Another_table_of_the_template_is_read_as_before()
    {
        Use(Spec(ReportDatasetSourceShape.Wide, ReportDatasetJoinKind.TemplateTable, new DatasetJoinTarget(Sheet: "S", Table: "Other")));

        Assert.Empty((await PreviewAsync()).Rows);
        await _store.DidNotReceiveWithAnyArgs().RegistryIdsAsync(default!, default);
    }

    [Theory]
    [InlineData(ReportDatasetJoinKind.PermitHeader, "CLOSED", "NOPE", null, null)]
    [InlineData(ReportDatasetJoinKind.PermitTable, "OPEN", "OPEN", "CLOSED", "NOPE")]
    [InlineData(ReportDatasetJoinKind.Registry, "CLOSED", "NOPE", null, null)]
    public async Task The_columns_of_a_closed_one_are_answered_like_those_of_a_missing_one(
        ReportDatasetJoinKind kind, string closed, string missing, string? closedTable, string? missingTable)
    {
        var queries = Queries();

        var one = await queries.DescribeJoinAsync(kind, closed, closedTable, CancellationToken.None);
        var other = await queries.DescribeJoinAsync(kind, missing, missingTable, CancellationToken.None);

        Assert.Equal(JsonSerializer.Serialize(other), JsonSerializer.Serialize(one));
        Assert.Equal((string.Empty, false, 0), (one.ViewName, one.Exists, one.Columns.Count));
        await _views.DidNotReceiveWithAnyArgs().DescribeJoinAsync(default, default!, default, default);
        Assert.Same(Schema, await queries.DescribeJoinAsync(kind, " OPEN ", " OPEN ", CancellationToken.None));
        Assert.Same(Schema, await queries.DescribeJoinAsync(null, "TEMPLATE", null, CancellationToken.None));
    }

    /// <summary>A dataset that works goes on being published; what two codes share is told.</summary>
    [Fact]
    public async Task A_shared_name_is_a_warning_for_a_dataset_over_a_table()
    {
        _views.DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, "OPEN", null, Arg.Any<CancellationToken>()).Returns(Schema with { NameShared = true });

        var found = await _checker.CheckAsync(
            Spec(ReportDatasetSourceShape.Wide, ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: " OPEN\t")), null, _profile, CancellationToken.None);

        Assert.DoesNotContain(found, d => d.Level == DatasetDiagnosticLevel.Error);
        Assert.Equal("rds.check.permitViewShared", Assert.Single(found, d => d.Level == DatasetDiagnosticLevel.Warning).MessageKey);
    }

    [Theory]
    [InlineData(ReportDatasetSourceShape.Wide)]
    [InlineData(ReportDatasetSourceShape.CalcSubject)]
    public async Task A_join_of_no_known_kind_is_neither_kept_nor_read(ReportDatasetSourceShape shape)
    {
        var spec = Spec(shape, (ReportDatasetJoinKind)255, new DatasetJoinTarget(PermitType: "OPEN"));
        Use(spec);

        var save = await Assert.ThrowsAsync<BusinessRuleException>(
            () => new SaveReportDatasetHandler(_store, _access, _user, Substitute.For<IClock>()).CreateAsync(spec, CancellationToken.None));
        Assert.Equal("rds.check.joinTarget", Assert.Single((IReadOnlyList<DatasetDiagnostic>)save.Details!["diagnostics"]!).MessageKey);
        await _store.DidNotReceiveWithAnyArgs().CreateAsync(default!, default, default);
        await Assert.ThrowsAsync<BusinessRuleException>(PreviewAsync);
        await Assert.ThrowsAsync<BusinessRuleException>(CountAsync);
    }

    private Task<DatasetPreview> PreviewAsync()
        => new PreviewReportDatasetHandler(_store, _views, Substitute.For<IAuditWriter>(), _access, _user, Substitute.For<IClock>())
            .HandleAsync(5, new PreviewReportDatasetRequest(1, null, null, null, null), CancellationToken.None);

    private Task<DatasetJoinCardinality> CountAsync() => Queries().CheckJoinAsync(5, new CheckReportDatasetJoinRequest(1, "other"), CancellationToken.None);

    private Task<ReportDatasetPublishedDto> PublishAsync()
        => new PublishReportDatasetHandler(_store, _views, _checker, Substitute.For<IAuditWriter>(), _access, _user, Substitute.For<IClock>())
            .HandleAsync(5, new PublishReportDatasetRequest(Convert.ToBase64String(Version), "first"), CancellationToken.None);

    private ReportDatasetQueries Queries() => new(_store, _views, _checker, new ReportDatasetCoverage(_store), _access, _user);

    private void Use(ReportDatasetSpec spec)
        => _store.GetDraftAsync(5, Arg.Any<CancellationToken>())
            .Returns(new ReportDatasetRevisionSpec(5, 50, 1, ReportDatasetRevisionStatus.Draft, spec, Version));

    private static ReportDatasetSpec Spec(ReportDatasetSourceShape shape, ReportDatasetJoinKind kind, DatasetJoinTarget target)
    {
        var calc = shape == ReportDatasetSourceShape.CalcSubject;
        var source = new DatasetSourceSpec(
            null, calc ? string.Empty : "T", calc ? string.Empty : "S", calc ? string.Empty : "Fact", shape, null, null, null, null, null,
            new Dictionary<string, DatasetMapSpec> { ["Number"] = new(ReportDatasetMapKind.Column, Column: "Number", Join: "other") },
            [new DatasetJoinSpec("other", kind, target, [new("Number", "Number")])]) with
        { CalcSubjectCode = calc ? "FLOW" : null };
        return new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, "Data", new Dictionary<string, string> { ["en"] = "Data" }, null, "SSRS",
            [new DatasetColumnSpec("Number", ReportDatasetColumnKind.Text)], [source]);
    }
}