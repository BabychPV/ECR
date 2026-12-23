using Ecr.Application.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Adapters.PiAf;

/// <summary>Registration of the PI AF adapters.</summary>
public static class DependencyInjection
{
    /// <summary>Adds both read transports.</summary>
    /// <remarks>
    /// ⚠ Both transports are ALWAYS registered, and the choice between them is
    /// <c>ext.DataSource.Transport</c>, i.e. a setting, not a code branch
    /// (FR-11.2). Registering "the one that is needed" would mean that changing a
    /// source in configuration requires a rebuild.
    ///
    /// ⛔ <c>IExternalDataSink</c> is never registered - it does not exist
    /// (D-44): the system reads from external sources and does not write to them.
    /// </remarks>
    /// <param name="services">Container.</param>
    /// <param name="collection">Chunking and deletion of vanished points (D-462); <c>null</c> - product defaults.</param>
    /// <param name="piSqlClient">PI SQL Client settings (D-462); <c>null</c> - defaults.</param>
    public static IServiceCollection AddPiAfAdapters(
        this IServiceCollection services,
        CollectionRunnerOptions? collection = null,
        PiSqlClientOptions? piSqlClient = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(piSqlClient ?? new PiSqlClientOptions(null));

        // HttpClient via a factory: a client created by hand and stored in a field
        // keeps connections after a DNS change, and collection starts going to an
        // address that no longer exists.
        //
        // ⚠ The timeout is 30 s, not the default 100 s (Q-250). GetAsync retries
        // a 5xx/timeout response up to three times with pauses of 2 s and 4 s
        // (PiWebApiDataSource.MaxAttempts/RetryDelay): with the default 100 s
        // a single "half-alive" source response (TCP accepts, no body
        // is returned) stretched one collection attempt to ~306 s (3x100 s + 2 s +
        // 4 s), holding a Quartz worker (default pool ~10) for all that
        // time - and `CollectionRunner.RunAsync` goes through intervals and attributes
        // SEQUENTIALLY, so a slow source multiplied this delay on every
        // catch-up step. There is no documented PI Web
        // API response SLA in this repository - 30 s was taken as a practical threshold of "slow
        // enough not to wait", not from the vendor's reference.
        services.AddHttpClient<PiWebApiDataSource>()
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(PiWebApiDataSource.RequestTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(
                () => PiWebApiAuthentication.CreatePrimaryHandler(PiWebApiAuthMode.Bearer));

        // Negotiate mode (secret `Negotiate` or absent, D-34) - a separate
        // client: process credentials are a property of the HANDLER, not the request,
        // so header modes and Windows authentication cannot share
        // one connection pool. The timeout is the same as above (Q-250).
        services.AddHttpClient(PiWebApiAuthentication.NegotiateClientName)
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(PiWebApiDataSource.RequestTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(
                () => PiWebApiAuthentication.CreatePrimaryHandler(PiWebApiAuthMode.Negotiate));

        // ⛔ Via a TYPED client, not `AddScoped<IExternalDataSource,
        // PiWebApiDataSource>()`. The difference is not stylistic: the second form builds
        // the adapter itself and takes `HttpClient` from the container - i.e. the client with
        // the NAME `""`, which none of the configuration above touched. Collection
        // went through exactly that one: the 30 s timeout (Q-250) had no effect, the default
        // 100 s remained, and a "half-alive" source response stretched one attempt to
        // ~306 s - exactly the behavior that comment describes as fixed.
        // Found as `BE-21`: a connection test in a test went to the real
        // network despite the replaced transport of the named client.
        services.AddScoped<IExternalDataSource>(sp => sp.GetRequiredService<PiWebApiDataSource>());
        services.AddScoped<IExternalDataSource, PiSqlClientDataSource>();

        // P-1126-SRCCRED: validation from the form body (§13.1) and ODBC pool reset after a credentials change (R-20).
        services.AddScoped<IExternalConnectionProbe, PiSqlClientDataSource>();

        // ✎ integ-calc-pi-1: calculation flows read PI SQL Client views as a table (parameters → positional `?`) and event IDs for reconciliation.
        services.AddScoped<IExternalTableSource, PiSqlClientDataSource>();
        services.AddScoped<IExternalEventIdSource, PiSqlClientDataSource>();
        // ✎ integ-pi-source-wizard: RTQP view/table function columns and a preview for the "Add PI data" wizard.
        services.AddScoped<ISourceObjectCatalog, PiSqlClientDataSource>();
        services.AddSingleton<IConnectionPoolReset, OdbcPoolReset>();

        services.AddScoped<SourceUnitConverter>();
        services.AddScoped<CatchUpPlanner>();
        services.AddScoped<PiAfCatalogReader>();
        services.AddScoped<ISourceCatalogReader>(sp => sp.GetRequiredService<PiAfCatalogReader>());

        // ⚠ Via a factory, not `AddScoped<ICollectionRunner, CollectionRunner>()`: the D-462 settings are a record, and
        // the container would not substitute it into the collector's optional parameter (the other optional ones are test defaults).
        var runnerOptions = collection ?? CollectionRunnerOptions.Default;
        services.AddScoped<ICollectionRunner>(sp => new CollectionRunner(
            sp.GetServices<IExternalDataSource>(),
            sp.GetRequiredService<SourceUnitConverter>(),
            sp.GetRequiredService<CatchUpPlanner>(),
            sp.GetRequiredService<ICollectionStore>(),
            logger: sp.GetService<Microsoft.Extensions.Logging.ILogger<CollectionRunner>>(),
            options: runnerOptions));

        return services;
    }
}

/// <summary>Resets the process ODBC pool (R-20): connections with the old password do not return from the driver manager pool.</summary>
public sealed class OdbcPoolReset : IConnectionPoolReset
{
    /// <inheritdoc />
    public void Reset() => System.Data.Odbc.OdbcConnection.ReleaseObjectPool();
}
