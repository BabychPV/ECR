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
        _views.PreviewAsync(50, Arg.Any<byte[]?>(), 1, null, null, null, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new DatasetPreview([], []));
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
            await _views.DidNotReceiveWithAnyArgs().PreviewAsync(default, default, default, default, default, default, default, default);
        }


        await _views.DidNotReceiveWithAnyArgs().GenerateAsync(default, default);
    }

    /// <summary>Drafts in a published data set are seen by every reader of its reports: the author is told, and the journal says who published them.</summary>
    /// <remarks>Mutation: the warning or the numbers in the journal left out - red.</remarks>
    [Theory]
    [InlineData(DatasetRowsAnswer.LeaveOut, DatasetRowsAnswer.LeaveOut, "{\"dataset\":\"D\",\"revision\":1}")]
    [InlineData(DatasetRowsAnswer.Show, DatasetRowsAnswer.LeaveOut, "{\"dataset\":\"D\",\"revision\":1,\"sourcesWithDrafts\":[1],\"sourcesWithRowsNotInForce\":[]}")]
    [InlineData(DatasetRowsAnswer.LeaveOut, DatasetRowsAnswer.Show, "{\"dataset\":\"D\",\"revision\":1,\"sourcesWithDrafts\":[],\"sourcesWithRowsNotInForce\":[1]}")]
    public async Task Drafts_that_a_published_data_set_shows_are_told_and_kept_in_the_journal(
        DatasetRowsAnswer drafts, DatasetRowsAnswer notInForce, string kept)
    {
        var spec = Spec("TYPE_A");
        spec = spec with { Code = "D", Sources = [spec.Sources[0] with { Base = spec.Sources[0].Base! with { Drafts = drafts, NotInForce = notInForce } }] };
        Use("right", spec);
        _store.PublishDraftAsync(5, Arg.Any<byte[]>(), UserId, "first", Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new ReportDatasetRevisionInfo(50, 1, ReportDatasetRevisionStatus.Published, null, null, null));
        _views.GenerateAsync(5, Arg.Any<CancellationToken>()).Returns([new DatasetViewResult("ds_D", "Created", null)]);
        var journal = Substitute.For<IAuditWriter>();

        var published = await new PublishReportDatasetHandler(
                _store, _views, new ReportDatasetChecker(_store, _views, new ReportDatasetLimits()), journal, _access, _user, Substitute.For<IClock>())
            .HandleAsync(5, new PublishReportDatasetRequest(Convert.ToBase64String(Version), "first"), CancellationToken.None);

        Assert.Equal(
            drafts == DatasetRowsAnswer.Show ? ["rds.check.baseDraftsShown"] : [],
            published.Diagnostics.Where(d => d.Level == DatasetDiagnosticLevel.Warning).Select(d => d.MessageKey));
        await journal.Received(1).WritePublicationEventAsync(Arg.Is<PublicationEventRecord>(e => e.ResultDiffJson == kept), Arg.Any<CancellationToken>());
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

    /// <summary>A join is read only when it is known: the preview and the count of a join do not run the whole check, so they ask for it themselves.</summary>
    [Theory]
    [InlineData("other", ReportDatasetJoinKind.PermitHeader, "TYPE_A", null, true)]
    [InlineData("\t", ReportDatasetJoinKind.PermitHeader, "TYPE_A", null, false)]
    [InlineData("other", (ReportDatasetJoinKind)255, "TYPE_A", null, false)]
    [InlineData("other", ReportDatasetJoinKind.TemplateTable, "TYPE_A", "OPEN", false)]
    [InlineData("other", ReportDatasetJoinKind.PermitHeader, " ", null, false)]
    [InlineData("other", ReportDatasetJoinKind.PermitTable, "TYPE_A", null, false)]
    [InlineData("other", ReportDatasetJoinKind.PermitTable, "TYPE_A", "OPEN", true)]
    [InlineData("other", ReportDatasetJoinKind.PermitTable, "TYPE_A", "CLOSED", false)]
    [InlineData("other", ReportDatasetJoinKind.PermitTable, "TYPE_A", "NOPE", false)]
    [InlineData("other", ReportDatasetJoinKind.Registry, "OPEN", null, true)]
    [InlineData("other", ReportDatasetJoinKind.Registry, "CLOSED", null, false)]
    [InlineData("other", ReportDatasetJoinKind.Registry, "NOPE", null, false)]
    [InlineData("other", ReportDatasetJoinKind.Registry, null, null, false)]
    public async Task A_join_is_read_only_when_it_is_known(string alias, ReportDatasetJoinKind kind, string? code, string? table, bool known)
    {
        const int Open = 41, Closed = 42;
        _store.PermitTableRegistriesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new DatasetPermitTableRegistry("TYPE_A", "OPEN", Open), new DatasetPermitTableRegistry("TYPE_A", "CLOSED", Closed)]);
        _store.RegistryIdsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, int> { ["OPEN"] = Open, ["CLOSED"] = Closed });
        var spec = Joined(new DatasetJoinSpec(alias, kind, new DatasetJoinTarget(PermitType: code, Table: table, Registry: code, Sheet: "S"), [new("Number", "Number")]));
        Use("right", spec);
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = UserId }.Permission(PreviewReportDatasetHandler.Permission).Permission(SaveReportDatasetHandler.Permission)
                .Permission("Registry.View").Deny(ResourceKind.Registry, Closed).Build());
        var checker = new ReportDatasetChecker(_store, _views, new ReportDatasetLimits());
        Func<Task>[] reads =
        [
            () => new PreviewReportDatasetHandler(_store, _views, Substitute.For<IAuditWriter>(), _access, _user, Substitute.For<IClock>())
                .HandleAsync(5, new PreviewReportDatasetRequest(1, null, null, null, null), CancellationToken.None),
            () => new ReportDatasetQueries(_store, _views, checker, new ReportDatasetCoverage(_store), _access, _user)
                .CheckJoinAsync(5, new CheckReportDatasetJoinRequest(1, alias), CancellationToken.None),
        ];

        foreach (var read in reads)
        {
            var refusal = await Record.ExceptionAsync(read);
            if (known)
            {
                Assert.Null(refusal);
                continue;
            }

            var said = (IReadOnlyList<DatasetDiagnostic>)Assert.IsType<BusinessRuleException>(refusal).Details!["diagnostics"]!;
            Assert.Equal("rds.check.joinTargetMissing", Assert.Single(said).MessageKey);
        }
    }

    /// <summary>A source starts only from what its reader may see: a table needs the right to its permit as well, and a refusal doesn't say which one is closed.</summary>
    [Theory]
    [InlineData(ReportDatasetSourceShape.PermitTable, "OPEN", null, true)]
    [InlineData(ReportDatasetSourceShape.PermitTable, "CLOSED", null, false)]
    [InlineData(ReportDatasetSourceShape.PermitTable, "NOPE", null, false)]
    [InlineData(ReportDatasetSourceShape.PermitTable, "OPEN", Registry, false)]
    [InlineData(ReportDatasetSourceShape.Registry, "OPEN", null, true)]
    [InlineData(ReportDatasetSourceShape.Registry, "CLOSED", null, false)]
    [InlineData(ReportDatasetSourceShape.Registry, "NOPE", null, false)]
    public async Task A_table_or_a_registry_is_read_only_when_it_is_known(ReportDatasetSourceShape shape, string code, int? denied, bool known)
    {
        const int Open = 41, Closed = 42;
        var isTable = shape == ReportDatasetSourceShape.PermitTable;
        var kind = isTable ? ReportDatasetJoinKind.PermitTable : ReportDatasetJoinKind.Registry;
        _store.PermitTableRegistriesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new DatasetPermitTableRegistry("TYPE_A", "OPEN", Open), new DatasetPermitTableRegistry("TYPE_A", "CLOSED", Closed)]);
        _store.RegistryIdsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, int> { ["OPEN"] = Open, ["CLOSED"] = Closed });
        var (target, table) = isTable ? ("TYPE_A", code) : (code, null);
        _views.DescribeJoinAsync(kind, target, table, Arg.Any<CancellationToken>()).Returns(
            new DatasetSourceSchema("v", Exists: true, [new DatasetSourceColumn("Number", "nvarchar", ReportDatasetColumnKind.Text, false, false)]));
        var spec = Spec("TYPE_A");
        var start = isTable ? new DatasetBaseSpec(PermitType: " TYPE_A ", Table: code + " ") : new DatasetBaseSpec(Registry: code + " ");
        spec = spec with
        {
            Sources = [spec.Sources[0] with { Shape = shape, Base = start with { Drafts = DatasetRowsAnswer.LeaveOut, NotInForce = DatasetRowsAnswer.Show } }],
        };
        Use("right", spec);
        var access = new AccessBuilder { UserId = UserId }.Permission(PreviewReportDatasetHandler.Permission).Permission(SaveReportDatasetHandler.Permission)
            .Permission("Registry.View").Deny(ResourceKind.Registry, Closed);
        var profile = (denied is { } id ? access.Deny(ResourceKind.Registry, id) : access).Build();
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);

        var found = await new ReportDatasetChecker(_store, _views, new ReportDatasetLimits()).CheckAsync(spec, null, profile, CancellationToken.None);
        var refusal = await Record.ExceptionAsync(
            () => new PreviewReportDatasetHandler(_store, _views, Substitute.For<IAuditWriter>(), _access, _user, Substitute.For<IClock>())
                .HandleAsync(5, new PreviewReportDatasetRequest(1, null, null, null, null), CancellationToken.None));

        var expected = isTable ? "rds.check.permitTypeMissing" : "rds.check.registryMissing";
        Assert.Equal(known ? [] : [expected], found.Where(d => d.Level == DatasetDiagnosticLevel.Error).Select(d => d.MessageKey));
        if (known)
        {
            Assert.Null(refusal);
            return;
        }

        var said = (IReadOnlyList<DatasetDiagnostic>)Assert.IsType<BusinessRuleException>(refusal).Details!["diagnostics"]!;
        Assert.Equal(expected, Assert.Single(said).MessageKey);
        await _views.DidNotReceive().DescribeJoinAsync(kind, target, table, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ReportDatasetJoinKind.PermitHeader, null)]
    [InlineData(ReportDatasetJoinKind.PermitTable, "OPEN")]
    public async Task A_shared_name_of_a_joined_view_is_told_and_the_code_that_is_read_has_no_spaces(ReportDatasetJoinKind kind, string? table)
    {
        _store.PermitTableRegistriesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new DatasetPermitTableRegistry("TYPE_A", "OPEN", Registry)]);
        var schema = new DatasetSourceSchema("v", Exists: true, [new DatasetSourceColumn("Number", "nvarchar", ReportDatasetColumnKind.Text, false, false)]);
        _views.DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, "TYPE_A", null, Arg.Any<CancellationToken>()).Returns(schema);
        var padded = table is null ? null : $"{table}\t";
        var spec = Joined(new DatasetJoinSpec("other", kind, new DatasetJoinTarget(PermitType: " TYPE_A ", Table: padded), [new("Number", "Number")]));
        var checker = new ReportDatasetChecker(_store, _views, new ReportDatasetLimits());

        // The header is the view of the base too: one reading serves both, and both say it.
        _views.DescribeJoinAsync(kind, "TYPE_A", table, Arg.Any<CancellationToken>()).Returns(schema with { NameShared = true });

        var found = await checker.CheckAsync(spec, null, Profile("right"), CancellationToken.None);

        var errors = found.Where(d => d.Level == DatasetDiagnosticLevel.Error).ToList();
        Assert.Equal(kind == ReportDatasetJoinKind.PermitHeader ? 2 : 1, errors.Count);
        Assert.All(errors, e => Assert.Equal("rds.check.permitViewShared", e.MessageKey));
    }

    private static ReportDatasetSpec Joined(DatasetJoinSpec join)
    {
        var spec = Spec("TYPE_A");
        return spec with { Sources = [spec.Sources[0] with { Joins = [join] }] };
    }

    /// <summary>F448: a level of the gas composition is read as the registry with its role, under the right to that registry.</summary>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task The_gas_composition_is_read_by_whoever_may_read_its_registry(bool setUp, bool right, bool missing)
    {
        _store.GasLevelRegistriesAsync(Arg.Any<CancellationToken>()).Returns(
            setUp ? new Dictionary<DatasetGasLevel, string> { [DatasetGasLevel.Flow] = "PIPES" } : new Dictionary<DatasetGasLevel, string>());
        _store.RegistryIdsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<string>>().Where(c => c == "PIPES").ToDictionary(c => c, _ => 77));
        _views.DescribeJoinAsync(ReportDatasetJoinKind.Registry, "PIPES", null, Arg.Any<CancellationToken>()).Returns(
            new DatasetSourceSchema("reg_PIPES", Exists: true, [new DatasetSourceColumn("Number", "nvarchar", ReportDatasetColumnKind.Text, false, false)]));
        var spec = Spec("TYPE_A");
        spec = spec with
        {
            Sources =
            [
                spec.Sources[0] with
                {
                    Shape = ReportDatasetSourceShape.GasComposition,
                    Base = new DatasetBaseSpec(GasLevel: DatasetGasLevel.Flow, Drafts: DatasetRowsAnswer.LeaveOut, NotInForce: DatasetRowsAnswer.Show),
                },
            ],
        };

        var found = await new ReportDatasetChecker(_store, _views, new ReportDatasetLimits())
            .CheckAsync(spec, null, Profile(right ? "right" : "none"), CancellationToken.None);

        Assert.Equal(missing, found.Any(d => d.MessageKey == "rds.check.gasMissing"));
        await _views.Received(missing ? 0 : 1).DescribeJoinAsync(ReportDatasetJoinKind.Registry, "PIPES", null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ReportDatasetSourceShape.Permit)]
    [InlineData(ReportDatasetSourceShape.PermitTable)]
    [InlineData(ReportDatasetSourceShape.Registry)]
    [InlineData(ReportDatasetSourceShape.GasComposition)]
    public async Task Every_start_can_be_read(ReportDatasetSourceShape shape)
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

        Assert.DoesNotContain(found, d => d.MessageKey == "rds.check.baseNotBuilt");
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
