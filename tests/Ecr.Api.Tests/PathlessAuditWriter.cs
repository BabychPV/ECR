using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Api.Tests;

/// <summary>
/// The real <see cref="AuditWriter"/> of a server of the version before F187: a move leaves its security event and its renames, but no record of the path
/// of the project (<c>Project.VersionPath</c>). Used where a test is about moves nobody has kept the path of.
/// </summary>
/// <param name="inner">The real writer.</param>
/// <param name="server">Which of the two versions is running now.</param>
internal sealed class PathlessAuditWriter(IAuditWriter inner, PathlessAuditWriter.Server server) : IAuditWriter
{
    /// <summary>Type of the record in the journal.</summary>
    public const string PathType = "Project.VersionPath";

    /// <summary>The switch of a test.</summary>
    /// <param name="isOld">The server keeps no path.</param>
    public sealed class Server(bool isOld)
    {
        public bool IsOld { get; set; } = isOld;

        /// <summary>The record of the path is written, and then the move fails.</summary>
        public bool FailsAfterPath { get; set; }

        /// <summary>For <see cref="EcrApiFactory.ExtraServices"/>.</summary>
        /// <param name="services">Services of the application.</param>
        public void Install(IServiceCollection services)
            => services.AddScoped<IAuditWriter>(sp => new PathlessAuditWriter(ActivatorUtilities.CreateInstance<AuditWriter>(sp), this));
    }

    public async Task WriteStructureChangeAsync(StructureChangeRecord change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        var isPath = change.EntityType == PathType;
        if (isPath && server.IsOld)
        {
            return;
        }

        await inner.WriteStructureChangeAsync(change, ct).ConfigureAwait(false);
        if (isPath && server.FailsAfterPath)
        {
            throw new InvalidOperationException("The move fails after the record of the path (test F187).");
        }
    }

    public Task WriteCellChangesAsync(IReadOnlyList<CellChangeRecord> changes, CancellationToken ct) => inner.WriteCellChangesAsync(changes, ct);

    public Task WriteSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct) => inner.WriteSecurityEventAsync(evt, ct);

    public Task WriteSecurityEventsAsync(IReadOnlyList<SecurityEventRecord> events, CancellationToken ct) => inner.WriteSecurityEventsAsync(events, ct);

    public Task WriteIndependentSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct) => inner.WriteIndependentSecurityEventAsync(evt, ct);

    public Task WritePublicationEventAsync(PublicationEventRecord evt, CancellationToken ct) => inner.WritePublicationEventAsync(evt, ct);
}
