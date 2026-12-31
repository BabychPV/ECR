using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Api.Tests;

/// <summary>Lets another person save after a save of cells has read the old values and before its transaction.</summary>
internal sealed class BeforeTheWrite : DbTransactionInterceptor
{
    private static readonly HttpContextAccessor Request = new();
    private Func<Task>? _other;

    /// <summary>The other person has saved.</summary>
    public bool Done { get; private set; }

    /// <summary>The write of this context instead of the next request of a page: a source writes without a request.</summary>
    public DbContext? Of { get; set; }

    /// <summary>The other person saves in the next save of cells.</summary>
    public void Arm(Func<Task> other) => _other = other;

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
    {
        if ((Of is null ? Request.HttpContext?.Request.Method == HttpMethods.Patch : ReferenceEquals(eventData.Context, Of))
            && Interlocked.Exchange(ref _other, null) is { } other)
        {
            await other().ConfigureAwait(false);
            Done = true;
        }

        return result;
    }
}
