// src/Ecr.Infrastructure/Persistence/PublicationOrder.cs
using System.Data;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IPublicationOrder"/> as an application lock of the transaction.</summary>
public sealed class PublicationOrder(EcrDbContext db) : IPublicationOrder
{
    /// <summary>Name of the lock.</summary>
    public const string Resource = "ecr.publication-order";

    /// <summary>Key of the refusal: the other publication took too long.</summary>
    public const string BusyKey = "err.ECR-DOC-4091.publicationBusy";

    /// <summary>Name of the lock of retirements and library publications.</summary>
    public const string RetiredFieldsResource = "ecr.retired-fields";

    /// <inheritdoc />
    public Task EnterTemplateAsync(CancellationToken ct) => EnterAsync(db, Resource, "Exclusive", BusyKey, ct);

    /// <inheritdoc />
    public Task EnterMethodologyAsync(CancellationToken ct) => EnterAsync(db, Resource, "Shared", BusyKey, ct);

    /// <inheritdoc />
    public Task EnterRetiredFieldsAsync(CancellationToken ct)
        => EnterAsync(db, RetiredFieldsResource, "Exclusive", LockWaitGuard.MessageKey, ct);

    /// <summary>An application lock of the open transaction; the commit or the rollback gives it back.</summary>
    /// <param name="db">Context with the transaction.</param>
    /// <param name="resource">Name of the lock.</param>
    /// <param name="mode">Shared or Exclusive.</param>
    /// <param name="busyKey">Key of the refusal.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task EnterAsync(EcrDbContext db, string resource, string mode, string busyKey, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The lock is taken only in an open transaction: outside one it would be released at once.");
        }

        var result = new SqlParameter("@rc", SqlDbType.Int) { Direction = ParameterDirection.Output };
        await db.Database.ExecuteSqlRawAsync(
            "EXEC @rc = sp_getapplock @Resource = @res, @LockMode = @mode, @LockOwner = N'Transaction', @LockTimeout = @timeout;",
            [
                result,
                new SqlParameter("@res", resource),
                new SqlParameter("@mode", mode),
                new SqlParameter("@timeout", LockWaitGuard.LockTimeoutMs),
            ],
            ct).ConfigureAwait(false);
        if (result.Value is not int code || code < 0)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.SheetBusy,
                "Another change of the same kind is being saved. Nothing was saved; try again in a moment.",
                new Dictionary<string, object?> { ["messageKey"] = busyKey });
        }
    }
}
