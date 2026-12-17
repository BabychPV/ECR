// tests/Ecr.Api.Tests/Security/HeavyReadRateLimitTests.cs
using System.Reflection;
using Ecr.Api.Controllers;
using Ecr.Api.Security;
using Microsoft.AspNetCore.RateLimiting;
using Xunit;

namespace Ecr.Api.Tests.Security;

/// <summary>
/// ⛔ S-9 (аудит 17.12): важкі читання без межі частоти — перевірка приєднання набору звіту, план нічного перенесення архіву
/// і статистика задач — під наявною політикою пошуку (30 за 10 с на користувача, 429 <c>ECR-REQ-0429</c>).
/// </summary>
/// <remarks>Мутація (червоніє): прибрати <c>[EnableRateLimiting]</c> з будь-якої з трьох дій.</remarks>
public sealed class HeavyReadRateLimitTests
{
    [Theory]
    [InlineData(typeof(ReportDatasetsController), nameof(ReportDatasetsController.CheckJoin))]
    [InlineData(typeof(ProjectArchiveSettingsController), nameof(ProjectArchiveSettingsController.TransferPreview))]
    [InlineData(typeof(JobsStatisticsController), nameof(JobsStatisticsController.Statistics))]
    [Trait("Finding", "S-9")]
    public void Важке_читання_під_межею_пошуку(Type controller, string action)
    {
        var method = controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Single(m => m.Name == action);

        Assert.Equal(SearchRateLimitPolicy.PolicyName, method.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName);
    }
}
