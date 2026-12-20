using Ecr.Application.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Adapters.Sql;

/// <summary>Registration of the arbitrary SQL data source adapter.</summary>
public static class DependencyInjection
{
    /// <summary>Adds the <c>Sql</c> transport (FR-11.8).</summary>
    /// <param name="services">Service collection.</param>
    /// <returns>The same collection.</returns>
    /// <remarks>
    /// ⚠ Always registered, like both PI transports: the choice between them is
    /// <c>ext.DataSource.Transport</c>, i.e. configuration, not a code branch
    /// (FR-11.2). <c>CollectionRunner</c> takes all implementations of
    /// <see cref="IExternalDataSource"/> from the container and looks for the one whose <c>Transport</c>
    /// matches; so a SQL source appearing in production needs neither
    /// a rebuild nor a change to the collector.
    ///
    /// ⛔ <c>IExternalDataSink</c> is not registered — it does not exist (D-44).
    /// FLERT, like PI AF, is read and never written.
    /// </remarks>
    public static IServiceCollection AddSqlAdapters(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<IExternalDataSource, SqlDataSource>();

        // D-476: snapshot of the FLERT gas composition reference (read-only, the transaction is always rolled back).
        services.AddScoped<IExternalTableSource, SqlDataSource>();

        // P-1126-SRCCRED: check from the form body (§13.1) and pool reset after credentials are replaced (R-20).
        services.AddScoped<IExternalConnectionProbe, SqlDataSource>();
        services.AddSingleton<IConnectionPoolReset, SqlClientPoolReset>();

        return services;
    }
}

/// <summary>Resets the process's SqlClient pool (R-20): connections with the old password are not returned from the pool.</summary>
public sealed class SqlClientPoolReset : IConnectionPoolReset
{
    /// <inheritdoc />
    public void Reset() => Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
}
