using Ecr.Adapters.PiAf;
using Ecr.Application.Errors;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// fx-pi-sync-int0503: сутність, чийого шляху (імені елемента) немає в базі AF, давала прогін збору
/// «Degraded, 0 точок, ECR-INT-0503» з загальною причиною «джерело недоступне» — на live так виглядала
/// сутність <c>FlareDailyReport_V</c> (ім'я вʼюхи, а не елемента AF). Джерело при цьому доступне.
/// </summary>
/// <remarks>
/// Тепер — та сама відмова шляху, що й у читанні поточних значень (<c>ECR-INT-0404 sourcePathNotFound</c>,
/// <c>ReadCurrentPathsAsync</c>): код каталогу з ключем і параметрами, і збирач показує справжню причину
/// (а журнал покриття — подію «джерело відмовило в даних»).
/// </remarks>
public sealed class PiSqlClientMissingElementTests
{
    [Fact]
    public void Відсутній_елемент_відмова_шляху_sourcePathNotFound_а_не_джерело_недоступне()
    {
        var refused = Assert.Throws<BusinessRuleException>(
            () => PiSqlClientDataSource.RequireTemplate(
                PiSqlClientDataSource.TemplateLookup.Missing, "Flert_real", "FlareDailyReport_V"));

        Assert.Equal("ECR-INT-0404", refused.ErrorCode);
        Assert.Equal("err.ECR-INT-0404.sourcePathNotFound", refused.Details!["messageKey"]);
        Assert.Equal("FlareDailyReport_V", refused.Details["path"]);
        Assert.Equal("Flert_real", refused.Details["code"]);
    }

    [Fact]
    public void Неоднозначне_імʼя_як_і_раніше_elementNameAmbiguous()
    {
        var refused = Assert.Throws<BusinessRuleException>(
            () => PiSqlClientDataSource.RequireTemplate(
                PiSqlClientDataSource.TemplateLookup.AmbiguousName, "Flert_real", "Twin|Flow"));

        Assert.Equal("ECR-INT-0422", refused.ErrorCode);
        Assert.Equal(PiSqlClientDataSource.ElementNameAmbiguousKey, refused.Details!["messageKey"]);
    }

    [Fact]
    public void Знайдений_шаблон_повертається()
        => Assert.Equal(
            "StackTemplate",
            PiSqlClientDataSource.RequireTemplate(
                PiSqlClientDataSource.TemplateLookup.Found("StackTemplate"), "Flert_real", "Stack1|Flow"));
}
