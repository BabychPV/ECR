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

/// <summary>F399: a source whose rows are permits of one type is checked, previewed and published; the other new bases still wait.</summary>
[Trait("Requirement", "F399")]
public sealed class ReportDatasetPermitSourceTests
{
    private const int UserId = 7;
    private const int Registry = 31;
    private const string Missing = "rds.check.permitTypeMissing";
    private static readonly byte[] Version = [1];

    private readonly IReportDatasetStore _store = Substitute.For<IReportDatasetStore>();
    private readonly IReportDatasetViewGenerator _views = Substitute.For<IReportDatasetViewGenerator>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();

    public ReportDatasetPermitSourceTests()
    {
        _user.UserId.Returns(UserId);
        _store.PermitTypeRegistriesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["TYPE_A"] = Registry });
        _views.DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, "TYPE_A", null, Arg.Any<CancellationToken>()).Returns(
            new DatasetSourceSchema("pt_TYPE_A", Exists: true, [new DatasetSourceColumn("Number", "nvarchar", ReportDatasetColumnKind.Text, false, false)]));
        _views.PreviewAsync(50, 1, null, null, null, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new DatasetPreview([], []));
    }

    [Theory]
    [InlineData("right", "TYPE_A", true)]
    [InlineData("grant", "TYPE_A", true)]
    [InlineData("none", "TYPE_A", false)]
    [InlineData("deny", "TYPE_A", false)]
    [InlineData("right", "TYPE_B", false)]
    public async Task Check_preview_and_publication_follow_the_rule_of_the_permit_type(string rule, string type, bool known)
    {
        Use(rule, Spec(type));
        var checker = new ReportDatasetChecker(_store, _views, new ReportDatasetLimits());
        var queries = await checker.CheckAsync(Spec(type), null, Profile(rule), CancellationToken.None);
        var preview = () => new PreviewReportDatasetHandler(_store, _views, Substitute.For<IAuditWriter>(), _access, _user, Substitute.For<IClock>())
            .HandleAsync(5, new PreviewReportDatasetRequest(1, null, null, null, null), CancellationToken.None);
        var publish = () => new PublishReportDatasetHandler(_store, _views, checker, Substitute.For<IAuditWriter>(), _access, _user, Substitute.For<IClock>())
            .HandleAsync(5, new PublishReportDatasetRequest(Convert.ToBase64String(Version), "first"), CancellationToken.None);

        if (known)
        {
            Assert.DoesNotContain(queries, d => d.Level == DatasetDiagnosticLevel.Error);
            Assert.Empty((await preview()).Rows);
        }
        else
        {
            // One answer, whatever the reason; nothing of the view is asked for.
            var said = Assert.Single(queries, d => d.Level == DatasetDiagnosticLevel.Error);
            Assert.Equal((Missing, type), (said.MessageKey, Assert.Single(said.MessageParams!).Value));
            foreach (var refusal in new[]
            {
                await Assert.ThrowsAsync<BusinessRuleException>(preview), await Assert.ThrowsAsync<BusinessRuleException>(publish),
            })
            {
                var listed = Assert.Single((IReadOnlyList<DatasetDiagnostic>)refusal.Details!["diagnostics"]!);
                Assert.Equal(JsonSerializer.Serialize(said), JsonSerializer.Serialize(listed));
            }

            await _views.DidNotReceiveWithAnyArgs().DescribeJoinAsync(default, default!, default, default);
            await _views.DidNotReceiveWithAnyArgs().PreviewAsync(default, default, default, default, default, default, default);
        }

        await _views.DidNotReceiveWithAnyArgs().GenerateRegistryViewAsync(default!, default);
        await _views.DidNotReceiveWithAnyArgs().GenerateAsync(default, default);
    }

    [Fact]
    public async Task A_name_of_a_view_that_two_types_share_is_told_by_the_check()
    {
        var schema = await _views.DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, "TYPE_A", null, CancellationToken.None);
        _views.DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, "TYPE_A", null, Arg.Any<CancellationToken>()).Returns(schema with { NameShared = true });

        var found = await new ReportDatasetChecker(_store, _views, new ReportDatasetLimits()).CheckAsync(Spec("TYPE_A"), null, Profile("right"), CancellationToken.None);

        Assert.Equal("rds.check.permitViewShared", Assert.Single(found, d => d.Level == DatasetDiagnosticLevel.Error).MessageKey);
    }

    /// <summary>The joined types are checked like the base.</summary>
    [Fact]
    public async Task Joined_types_are_checked_like_the_base()
    {
        var spec = Spec("TYPE_A");
        spec = spec with
        {
            Sources =
            [
                spec.Sources[0] with
                {
                    Joins = [new DatasetJoinSpec("other", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: "TYPE_B"), [new("Number", "Number")])],
                },
            ],
        };
        Use("right", spec);
        _views.DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, "TYPE_B", null, Arg.Any<CancellationToken>()).Returns(
            new DatasetSourceSchema("pt_TYPE_B", Exists: true, [new DatasetSourceColumn("Number", "nvarchar", ReportDatasetColumnKind.Text, false, false)]));
        var checker = new ReportDatasetChecker(_store, _views, new ReportDatasetLimits());

        var said = Assert.Single(
            await checker.CheckAsync(spec, null, Profile("right"), CancellationToken.None), d => d.Level == DatasetDiagnosticLevel.Error);
        Assert.Equal(("rds.check.joinTargetMissing", "other"), (said.MessageKey, Assert.Single(said.MessageParams!).Value));
        var preview = await Assert.ThrowsAsync<BusinessRuleException>(
            () => new PreviewReportDatasetHandler(_store, _views, Substitute.For<IAuditWriter>(), _access, _user, Substitute.For<IClock>())
                .HandleAsync(5, new PreviewReportDatasetRequest(1, null, null, null, null), CancellationToken.None));
        var publish = await Assert.ThrowsAsync<BusinessRuleException>(
            () => new PublishReportDatasetHandler(_store, _views, checker, Substitute.For<IAuditWriter>(), _access, _user, Substitute.For<IClock>())
                .HandleAsync(5, new PublishReportDatasetRequest(Convert.ToBase64String(Version), "first"), CancellationToken.None));
        var count = await Assert.ThrowsAsync<BusinessRuleException>(
            () => new ReportDatasetQueries(_store, _views, checker, new ReportDatasetCoverage(_store), _access, _user)
                .CheckJoinAsync(5, new CheckReportDatasetJoinRequest(1, "other"), CancellationToken.None));
        foreach (var refusal in new[] { preview, publish, count })
        {
            Assert.Equal(
                JsonSerializer.Serialize(said),
                JsonSerializer.Serialize(Assert.Single((IReadOnlyList<DatasetDiagnostic>)refusal.Details!["diagnostics"]!)));
        }

        await _views.DidNotReceive().DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, "TYPE_B", null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ReportDatasetSourceShape.Permit, false)]
    [InlineData(ReportDatasetSourceShape.PermitTable, true)]
    [InlineData(ReportDatasetSourceShape.Registry, true)]
    [InlineData(ReportDatasetSourceShape.GasComposition, true)]
    public async Task Only_a_permit_is_read_so_far(ReportDatasetSourceShape shape, bool refused)
    {
        var start = shape switch
        {
            ReportDatasetSourceShape.Permit => new DatasetBaseSpec(PermitType: "TYPE_A"),
            ReportDatasetSourceShape.PermitTable => new DatasetBaseSpec(PermitType: "TYPE_A", Table: "LIMITS"),
            ReportDatasetSourceShape.Registry => new DatasetBaseSpec(Registry: "SITES"),
            _ => new DatasetBaseSpec(GasLevel: DatasetGasLevel.Flow),
        };
        var spec = Spec("TYPE_A");
        spec = spec with
        {
            Sources = [spec.Sources[0] with { Shape = shape, Base = start with { Drafts = DatasetRowsAnswer.LeaveOut, NotInForce = DatasetRowsAnswer.Show } }],
        };

        var found = await new ReportDatasetChecker(_store, _views, new ReportDatasetLimits()).CheckAsync(spec, null, Profile("right"), CancellationToken.None);

        Assert.Equal(refused, found.Any(d => d.MessageKey == "rds.check.baseNotBuilt"));
    }

    /// <summary>The numbers are kept in the database and read by the SQL of the view: a name may change, a number may not.</summary>
    [Fact]
    public void The_numbers_of_the_answers_do_not_change()
    {
        Assert.Equal(["LeaveOut=0", "Show=1"], Numbers<DatasetRowsAnswer>());
        Assert.Equal(["Today=0", "Date=1", "Range=2"], Numbers<DatasetInForceDay>());
        Assert.Equal(["AsIs=0", "EachMonth=1"], Numbers<DatasetBaseTime>());
        Assert.Equal(["Flow=0", "Variant=1", "Component=2"], Numbers<DatasetGasLevel>());
        Assert.Equal((4, 5, 6, 7), ((int)ReportDatasetSourceShape.Permit, (int)ReportDatasetSourceShape.PermitTable,
            (int)ReportDatasetSourceShape.Registry, (int)ReportDatasetSourceShape.GasComposition));

        static string[] Numbers<T>()
            where T : struct, Enum
            => [.. Enum.GetValues<T>().Select(v => $"{v}={Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture)}")];
    }

    private void Use(string rule, ReportDatasetSpec spec)
    {
        _store.GetDraftAsync(5, Arg.Any<CancellationToken>())
            .Returns(new ReportDatasetRevisionSpec(5, 50, 1, ReportDatasetRevisionStatus.Draft, spec, Version));
        _store.IsArchivedAsync(5, Arg.Any<CancellationToken>()).Returns(false);
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(Profile(rule));
    }

    private static AccessProfile Profile(string rule)
    {
        var profile = new AccessBuilder { UserId = UserId }.Permission(PreviewReportDatasetHandler.Permission).Permission(PublishReportDatasetHandler.Permission)
            .Permission(SaveReportDatasetHandler.Permission);
        profile = rule is "right" or "deny" ? profile.Permission("Registry.View") : profile;
        profile = rule == "grant" ? profile.Grant(ResourceKind.Registry, Registry, GrantLevel.Read) : profile;
        return (rule == "deny" ? profile.Deny(ResourceKind.Registry, Registry) : profile).Build();
    }

    private static ReportDatasetSpec Spec(string type) => new(
        ReportDatasetSpec.CurrentSchema, "Permits", new Dictionary<string, string> { ["en"] = "Permits" }, null, "SSRS",
        [new DatasetColumnSpec("Number", ReportDatasetColumnKind.Text)],
        [
            new DatasetSourceSpec(
                null, string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.Permit, null, null, null, null, null,
                new Dictionary<string, DatasetMapSpec> { ["Number"] = new(ReportDatasetMapKind.Column, Column: "Number") },
                Base: new DatasetBaseSpec(
                    PermitType: type, Drafts: DatasetRowsAnswer.LeaveOut, NotInForce: DatasetRowsAnswer.LeaveOut, InForce: DatasetInForceDay.Today)),
        ]);
}
