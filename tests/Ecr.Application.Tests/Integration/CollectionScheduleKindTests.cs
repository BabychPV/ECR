using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// PI-FLOW-C: розклад збору для виду сутності, що точками не збирається (шаблон, вʼюха, шаблон подій, атрибут
/// шаблону подій), — відмова 422 <c>err.ECR-REQ-0422.sourceEntityNotCollectable</c>, а не «зелений» розклад із 0 точок.
/// </summary>
/// <remarks>
/// Мутаційний доказ (2026-12-09, власний worktree, після — відкат): прибрати <c>EventTemplate</c> з умови
/// <c>RequireCollectableKind</c> → червоніє <see cref="Шаблони_й_вʼюхи_відмова_422"/>.
/// </remarks>
public sealed class CollectionScheduleKindTests
{
    [Theory]
    [Trait("Requirement", "ФВ-13.13")]
    [InlineData(SourceEntityKind.EventTemplate)]
    [InlineData(SourceEntityKind.ElementTemplate)]
    [InlineData(SourceEntityKind.TemplateView)]
    [InlineData(SourceEntityKind.EventTemplateAttribute)]
    public void Шаблони_й_вʼюхи_відмова_422(SourceEntityKind kind)
    {
        var error = Assert.Throws<BusinessRuleException>(
            () => ListCollectionSchedulesHandler.RequireCollectableKind(kind, "HSE_401_Air"));

        Assert.Equal(ErrorCodes.RequestInvalid, error.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.sourceEntityNotCollectable", error.Details!["messageKey"]);
        Assert.Equal(kind.ToString(), error.Details["kind"]);
    }

    [Theory]
    [Trait("Requirement", "ФВ-13.13")]
    [InlineData(SourceEntityKind.Element)]
    [InlineData(SourceEntityKind.Attribute)]
    [InlineData(SourceEntityKind.TemplateAttribute)]
    [InlineData(SourceEntityKind.Unclassified)]
    public void Атрибути_й_елементи_дозволено(SourceEntityKind kind)
        => ListCollectionSchedulesHandler.RequireCollectableKind(kind, "0001|Name_En");
}
