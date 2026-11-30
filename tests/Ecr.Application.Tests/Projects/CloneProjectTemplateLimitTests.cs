// tests/Ecr.Application.Tests/Projects/CloneProjectTemplateLimitTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ access-med AC-4 (M4): клонування проєкту, що охоплює більше одного року, з шаблоном, який має ліміт документів на рік,
/// відхиляється тим самим правилом, що й приєднання шаблону (<c>templateLimitNeedsSingleYearProject</c>). Створення проєкту
/// (<c>CreateProjectHandler</c>) завжди дає один календарний рік — багаторічного періоду там не буває.
/// </summary>
/// <remarks>Мутація (локально): прибрати виклик <c>EnsureLimitFitsYears</c> у <c>CloneProjectHandler</c> — червоніє.</remarks>
public sealed class CloneProjectTemplateLimitTests
{
    private const int SourceId = 31;
    private const int TemplateVersionId = 501;

    [Theory]
    [InlineData(true, 2, true)]
    [InlineData(true, null, false)]
    [InlineData(false, 2, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "access-med")]
    public async Task Клон_багаторічного_проєкту_із_лімітом_шаблону_відхиляється_як_приєднання(bool multiYear, int? limit, bool rejected)
    {
        var source = new Project(
            EcrCode.Create("SRC_2026"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Src" }),
            new DateOnly(2026, 1, 1), multiYear ? new DateOnly(2027, 12, 31) : new DateOnly(2026, 12, 31),
            TemplateVersionId, PeriodKind.Monthly, 1, "Asia/Almaty");
        source.AttachTemplate(7, TemplateVersionId);

        var template = new Template(
            EcrCode.Create("TPL_LIMIT"), new LocalizedText(new Dictionary<string, string> { ["en"] = "T" }), 1, DateTime.UnixEpoch);
        template.SetMaxDocumentsPerProject(limit);

        var periods = Substitute.For<IPeriodStore>();
        periods.FindProjectAsync(SourceId, Arg.Any<CancellationToken>()).Returns(source);
        var templates = Substitute.For<ITemplateVersionStore>();
        templates.FindTemplateOfVersionAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(template);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = 9 }
            .Permission("Project.Manage").Permission("Document.View")
            .Grant(ResourceKind.Project, SourceId, GrantLevel.Manage).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        var handler = new CloneProjectHandler(
            periods, Substitute.For<IUnitOfWork>(), Substitute.For<IAuditWriter>(), user, Substitute.For<IClock>(), access,
            Substitute.For<IUserStore>(), templates);

        if (rejected)
        {
            var error = await Assert.ThrowsAsync<BusinessRuleException>(
                () => handler.HandleAsync(SourceId, "CLN_2027", CancellationToken.None));
            Assert.Equal("err.ECR-TMPL-0422.templateLimitNeedsSingleYearProject", error.Details!["messageKey"]);
        }
        else
        {
            // Правилом ліміту не відхилено: далі — обробка клонування (мок одиниці роботи нічого не робить), інша відмова не є предметом.
            var other = await Record.ExceptionAsync(() => handler.HandleAsync(SourceId, "CLN_2027", CancellationToken.None));
            Assert.False(other is BusinessRuleException { Details: { } d } && Equals(d.GetValueOrDefault("messageKey"), "err.ECR-TMPL-0422.templateLimitNeedsSingleYearProject"));
        }
    }
}