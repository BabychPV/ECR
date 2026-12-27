using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>F82: the unit of a template row is set, kept, removed, and refused in words when the catalogue does not have it.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait("Requirement", "F82")]
public sealed class RowDefUnitTests
{
    private const int Percent = 11;
    private static readonly DateTime Now = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly ITemplateVersionStore _store = Substitute.For<ITemplateVersionStore>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitCatalog _units = Substitute.For<IUnitCatalog>();
    private readonly TableDef _table;

    public RowDefUnitTests()
    {
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Lab");
        _table = builder.Table(sheet, "Gas");
        var draft = new TemplateVersion(templateId: 1, version: "1.0.0.0", createdByUserId: 7, utcNow: Now);
        draft.AddSheet(sheet);

        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Template.Edit").Build());
        _store.GetWithStructureAsync(1, Arg.Any<CancellationToken>()).Returns(draft);
        _store.HasDocumentsAsync(1, Arg.Any<CancellationToken>()).Returns(false);
        _units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase) { ["share"] = new(Percent, "share", 1) },
            new Dictionary<string, int>()));
    }

    [Fact]
    public async Task The_unit_is_set_kept_when_it_is_left_out_and_removed_by_zero()
    {
        Assert.Equal(Percent, (await SaveAsync(Percent)).UnitId);
        Assert.Equal(Percent, (await SaveAsync(unitId: null)).UnitId);
        Assert.Null((await SaveAsync(0)).UnitId);
        Assert.Null(Assert.Single(_table.Rows).UnitId);
    }

    /// <summary>The journal of the template says that the unit of the row was set.</summary>
    [Fact]
    public async Task The_unit_is_in_the_journal()
    {
        var written = new List<StructureChangeRecord>();
        await _audit.WriteStructureChangeAsync(Arg.Do<StructureChangeRecord>(written.Add), Arg.Any<CancellationToken>());

        await SaveAsync(Percent);

        var after = JsonDocument.Parse(Assert.Single(written).NewJson!).RootElement;
        Assert.Equal(Percent, after.GetProperty("UnitId").GetInt32());
    }

    [Fact]
    public async Task A_unit_the_catalogue_does_not_have_is_refused_and_nothing_is_saved()
    {
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => SaveAsync(404));

        Assert.Equal(ErrorCodes.TemplateInvalid, refused.ErrorCode);
        Assert.Equal("err.ECR-TMPL-0422.unknownRowUnit", refused.Details!["messageKey"]);
        Assert.Equal("404", refused.Details["unitId"]);
        Assert.Empty(_table.Rows);
    }

    private Task<RowDefDto> SaveAsync(int? unitId)
        => new SaveRowDefHandler(
                _store, new ChangeClassifier(), Substitute.For<IMetadataCache>(), _audit, _uow, _clock, _access, _user, units: _units)
            .HandleAsync(
                1, _table.Id, "METHANE",
                new SaveRowDefCommand(new Dictionary<string, string> { ["en"] = "Methane" }, null, RowKind.Item, null, false, UnitId: unitId),
                CancellationToken.None);
}
