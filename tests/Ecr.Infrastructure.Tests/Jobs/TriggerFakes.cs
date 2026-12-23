using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using NSubstitute;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Substitutes of <see cref="ICalculationTrigger"/>.</summary>
internal static class TriggerFakes
{
    /// <summary>
    /// The request for a document and year asks for its periods one by one, as the default of the port does: a substitute
    /// replaces default interface methods too.
    /// </summary>
    /// <param name="trigger">The substitute.</param>
    public static ICalculationTrigger PeriodByPeriod(this ICalculationTrigger trigger)
    {
        trigger.RequestSourceCascadeAsync(
                Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CascadeOrigins>(),
                Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                string? last = null;
                var queued = new List<int>();
                foreach (var period in call.ArgAt<IReadOnlyCollection<int>>(2))
                {
                    if (await trigger.RequestDependentsAsync(call.ArgAt<long>(0), new PeriodKey(period), call.ArgAt<CancellationToken>(5))
                        is { } id)
                    {
                        last = id;
                        queued.Add(period);
                    }
                }

                return new SourceCascadeEnqueued(last, queued);
            });
        return trigger;
    }
}
