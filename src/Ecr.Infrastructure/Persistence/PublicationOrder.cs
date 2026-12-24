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

    /// <inheritdoc />
    public Task EnterTemplateAsync(CancellationToken ct) => EnterAsync("Exclusive", ct);

    /// <inheritdoc />
    public Task EnterMethodologyAsync(CancellationToken ct) => EnterAsync("Shared", ct);

    private async Task EnterAsync(string mode, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The lock of publications is taken only in an open transaction: outside one it would be released at once.");
        }

        var result = new SqlParameter("@rc", SqlDbType.Int) { Direction = ParameterDirection.Output };
        await db.Database.ExecuteSqlRawAsync(
            "EXEC @rc = sp_getapplock @Resource = @res, @LockMode = @mode, @LockOwner = N'Transaction', @LockTimeout = @timeout;",
            [
                result,
                new SqlParameter("@res", Resource),
                new SqlParameter("@mode", mode),
                new SqlParameter("@timeout", LockWaitGuard.LockTimeoutMs),
            ],
            ct).ConfigureAwait(false);
        if (result.Value is not int code || code < 0)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.SheetBusy,
                "Another publication is being saved. Nothing was saved; try again in a moment.",
                new Dictionary<string, object?> { ["messageKey"] = BusyKey });
        }
    }
}
