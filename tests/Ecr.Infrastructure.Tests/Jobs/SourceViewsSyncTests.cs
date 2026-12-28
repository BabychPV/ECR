using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// PI-FLOW-C2: синк подій передає адаптеру вид сутності (вʼюха / запит за шаблоном) і читає атрибут ключа (AC-8);
/// відмову «вʼюхи немає» синки розпізнають за ключем каталогу (AC-9).
/// </summary>
/// <remarks>
/// Мутаційні докази (2026-12-10, worktree <c>integ-pi-data-flow-c2</c>, кожна окремо, збірка зелена, після — відкат):
/// С1 — <c>QueryOf</c> без <c>EntityKind</c> → червоніє <see cref="Запит_подій_несе_вид_і_атрибут_ключа"/>;
/// С2 — <c>IsViewMissing</c> без звірки <c>messageKey</c> → червоніє <see cref="Відмова_вʼюхи_немає_розпізнається_лише_за_своїм_ключем"/>.
/// </remarks>
public sealed class SourceViewsSyncTests
{
    private static readonly DateTime From = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public void Запит_подій_несе_вид_і_атрибут_ключа()
    {
        var view = new SourceEntity(5, "HSE_401_Air_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        view.SetKeyAttribute("IssueId");

        var query = SourceEventSyncJob.QueryOf(view, 5, From, From.AddDays(1), [new("Flow", SourceEventAttributeScope.Event)]);

        Assert.Equal((SourceEntityKind.TemplateView, "HSE_401_Air_V"), (query.EntityKind, query.Template));
        Assert.Equal(["Flow", "IssueId"], query.Attributes.Select(a => a.Name));

        // Порожній перелік — «усі атрибути»: ключ не додається, інакше звузив би читання до одного атрибута.
        Assert.Empty(SourceEventSyncJob.QueryOf(view, 5, From, From.AddDays(1), []).Attributes);
    }

    /// <summary>
    /// F338.5: an entity with a code of its own keeps the name of the view in its path. Mutation: <c>QueryOf</c> with <c>entity.Code</c> - the first case is red
    /// in both ways of reading; <c>NameInSource</c> without the look at the kind, or at the shape of the path - the last two are red.
    /// </summary>
    [Theory]
    [Trait("Finding", "F338")]
    [InlineData(SourceEntityKind.TemplateView, "Flare_Manual_V", "Flare_Manual_V")]
    [InlineData(SourceEntityKind.TemplateView, null, "OWN_CODE")]
    [InlineData(SourceEntityKind.TemplateView, " ", "OWN_CODE")]
    [InlineData(SourceEntityKind.TemplateView, @"\\Server\Db\Unit", "OWN_CODE")]
    [InlineData(SourceEntityKind.EventTemplate, "Flare", "OWN_CODE")]
    public void A_view_is_asked_for_by_its_own_name(SourceEntityKind kind, string? path, string asked)
    {
        var entity = new SourceEntity(5, "OWN_CODE", RegistrySourceKind.External, kind);
        entity.Describe(null, path);
        var roles = new SourceRoleRead(SourceReadMethod.View, null, []);

        Assert.Equal(asked, SourceEventSyncJob.QueryOf(entity, 5, From, From.AddDays(1), []).Template);
        Assert.Equal(asked, SourceEventSyncJob.QueryOf(entity, 5, From, From.AddDays(1), [], roles).Template);
    }

    [Fact]
    [Trait("Requirement", "ФВ-13.13")]
    public void Відмова_вʼюхи_немає_розпізнається_лише_за_своїм_ключем()
    {
        var missing = new BusinessRuleException(
            IExternalDataSource.QueryRefusedCode,
            "no view",
            new Dictionary<string, object?> { ["messageKey"] = IExternalDataSource.ViewMissingKey, ["view"] = "Permit_V" });

        Assert.True(SourceViewMissingEvent.IsViewMissing(missing, out var view));
        Assert.Equal("Permit_V", view);

        var other = new BusinessRuleException(
            IExternalDataSource.QueryRefusedCode,
            "other",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-INT-0422.eventIdMissing", ["view"] = "Permit_V" });
        Assert.False(SourceViewMissingEvent.IsViewMissing(other, out _));
        Assert.False(SourceViewMissingEvent.IsViewMissing(new InvalidOperationException("x"), out _));
    }
}
