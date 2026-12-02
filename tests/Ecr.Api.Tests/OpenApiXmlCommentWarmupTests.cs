using Ecr.Api.Startup;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// PT2-2: прогрів кешу XML-коментарів OpenAPI спирається на форму згенерованого коду; оновлення пакета, що її змінить,
/// має впасти тут, а не stack overflow на стенді Windows.
/// </summary>
public sealed class OpenApiXmlCommentWarmupTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "PT2-2")]
    public void Прогрів_знаходить_згенерований_кеш_коментарів()
    {
        var entries = OpenApiXmlCommentWarmup.Run(typeof(Program).Assembly);

        Assert.True(
            entries > 0,
            "Згенерований XmlCommentCache не знайдено або він порожній: генератор OpenAPI змінив форму — оновіть OpenApiXmlCommentWarmup.");
    }
}
