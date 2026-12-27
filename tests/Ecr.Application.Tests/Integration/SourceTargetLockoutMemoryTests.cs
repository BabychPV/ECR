// tests/Ecr.Application.Tests/Integration/SourceTargetLockoutMemoryTests.cs
using Ecr.Application.Integration;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>I20: the targets whose sign-in failed are kept up to a limit, and a paused one is never forgotten for the others.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage1)]
[Trait("Requirement", "I20")]
public sealed class SourceTargetLockoutMemoryTests
{
    private static readonly DateTime Now = new(2026, 12, 27, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Twenty_cycles_of_failed_targets_stay_under_the_limit()
    {
        const int limit = 1_000;
        var lockout = new SourceTargetLockout();
        for (var cycle = 0; cycle < 20; cycle++)
        {
            for (var target = 0; target < 200; target++)
            {
                lockout.RecordFailure($"{cycle}-{target}", Now.AddDays(cycle));
            }

            Assert.True(lockout.Count <= limit, $"{lockout.Count} targets are kept after {cycle + 1} cycles");
        }
    }

    [Fact]
    public void A_paused_target_and_the_failures_counted_last_are_not_forgotten_for_others()
    {
        var lockout = new SourceTargetLockout();
        for (var i = 0; i < SourceTargetLockout.MaxConsecutiveFailures; i++)
        {
            lockout.RecordFailure("paused", Now);
        }

        for (var target = 0; target < 5_000; target++)
        {
            lockout.RecordFailure($"other-{target}", Now.AddMinutes(1));
        }

        Assert.True(lockout.IsPaused("paused", Now.AddMinutes(14)));
        Assert.False(lockout.IsPaused("paused", Now + SourceTargetLockout.Pause));

        lockout.RecordFailure("other-4999", Now.AddMinutes(2));
        lockout.RecordFailure("other-4999", Now.AddMinutes(2));
        Assert.True(lockout.IsPaused("other-4999", Now.AddMinutes(3)));
    }
}
