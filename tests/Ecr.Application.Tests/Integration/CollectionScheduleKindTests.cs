using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// PI-FLOW-C: розклад збору для виду сутності, якого не обслуговує жоден тригер (вʼюха, атрибут шаблону подій), —
/// відмова 422 <c>err.ECR-REQ-0422.sourceEntityNotCollectable</c>. Шаблон подій і шаблон довідника синхронізує саме
/// розклад (синк подій / довідника), тож їм розклад дозволено (L-рев'ю #1092).
/// </summary>
/// <remarks>
/// Мутаційний доказ (2026-12-10, власний worktree, після — відкат): прибрати <c>TemplateView</c> з умови
/// <c>RequireCollectableKind</c> → червоніє <see cref="Вʼюхи_й_атрибути_шаблону_подій_відмова_422"/>; повернути
/// <c>EventTemplate</c> в умову → червоніє <see cref="Атрибути_елементи_й_шаблони_дозволено"/>.
/// </remarks>
public sealed class CollectionScheduleKindTests
{
    [Theory]
    [Trait("Requirement", "ФВ-13.13")]
    [InlineData(SourceEntityKind.TemplateView)]
    [InlineData(SourceEntityKind.EventTemplateAttribute)]
    public void Вʼюхи_й_атрибути_шаблону_подій_відмова_422(SourceEntityKind kind)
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
    [InlineData(SourceEntityKind.EventTemplate)]
    [InlineData(SourceEntityKind.ElementTemplate)]
    public void Атрибути_елементи_й_шаблони_дозволено(SourceEntityKind kind)
        => ListCollectionSchedulesHandler.RequireCollectableKind(kind, "0001|Name_En");
}
