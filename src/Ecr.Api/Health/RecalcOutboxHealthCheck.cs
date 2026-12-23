using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>Check <c>recalcoutbox</c>: declared for the tests, says nothing yet.</summary>
public sealed class RecalcOutboxHealthCheck(
    EcrDbContext db, IClock clock, IUiStringCatalog catalog, ICurrentUser currentUser, IAccessDecisionService access) : IHealthCheck
{
    private readonly object[] _later = [db, clock, catalog, currentUser, access];

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        => Task.FromResult(HealthCheckResult.Healthy(_later.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)));
}
