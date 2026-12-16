using Ecr.Api.Health;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// fx-purge-logfull-degraded: картка <c>calcpurge</c> жовта за останнім завершеним проходом прибирання, що зупинився
/// (live 11–16.12: шість ночей <c>logFull</c> без жодного сигналу в /admin/health).
/// Мутації: <c>Evaluate</c> повертає <c>null</c> для не-<c>Succeeded</c> — падають рядки Degraded; гілка журналу
/// зводиться до <c>stopped</c> — падають рядки причин журналу.
/// </summary>
public sealed class CalcPurgeHealthTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData("Succeeded", "{\"mode\":\"delete\",\"complete\":true,\"stopReason\":null}", null)]
    [InlineData("Succeeded", "{\"mode\":\"delete\",\"complete\":false,\"stopReason\":\"maxBatches\"}", null)]
    [InlineData("Degraded", "{\"mode\":\"delete\",\"batches\":0,\"stopReason\":\"logBackupRequired\"}", SupersededSweepOutcome.LogBackupRequired)]
    [InlineData("Degraded", "{\"mode\":\"delete\",\"batches\":0,\"stopReason\":\"logFull\"}", SupersededSweepOutcome.LogFull)]
    [InlineData("Degraded", "{\"mode\":\"delete\",\"stopReason\":\"logUnknown\"}", SupersededSweepOutcome.LogUnknown)]
    [InlineData("Degraded", "{\"mode\":\"aborted\",\"abortReason\":\"unknownStatus: X\"}", CalcPurgeHealthCheck.Stopped)]
    [InlineData("Failed", null, CalcPurgeHealthCheck.Stopped)]
    [InlineData("Degraded", "not json", CalcPurgeHealthCheck.Stopped)]
    public void Evaluate_за_статусом_і_причиною_останнього_проходу(string status, string? details, string? expected)
        => Assert.Equal(expected, CalcPurgeHealthCheck.Evaluate(status, details));
}
