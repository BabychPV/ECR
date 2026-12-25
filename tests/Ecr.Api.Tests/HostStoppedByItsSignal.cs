using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ecr.Api.Tests;

/// <summary>A host of a test that is stopped as the service is: by its own signal, once, and waited for.</summary>
/// <remarks>
/// ⛔ The test factory calls <see cref="IHost.StopAsync"/> itself, beside <c>app.Run()</c>, which answers the same signal: the host stopped
/// twice at the same time, the second stop did not wait for the running jobs, and the container was gone while they ended. Their rows
/// stayed open. All hosts of a run are one process for the queue, so the next host that stopped took such a row for lost work.
/// <para>Derived factories (<c>WithWebHostBuilder</c>) get their host from the factory they come from, so they are covered too.</para>
/// </remarks>
/// <param name="inner">The started host.</param>
/// <param name="stopWithin">After this time the test fails instead of holding the whole run.</param>
internal sealed class HostStoppedByItsSignal(IHost inner, TimeSpan stopWithin) : IHost, IAsyncDisposable
{
    // Taken now: the container is gone soon after the host has stopped.
    private readonly IHostApplicationLifetime _lifetime = inner.Services.GetRequiredService<IHostApplicationLifetime>();

    /// <inheritdoc />
    public IServiceProvider Services => inner.Services;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);

    /// <inheritdoc />
    /// <exception cref="TimeoutException">The host does not stop.</exception>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = _lifetime.ApplicationStopped.Register(() => stopped.TrySetResult()).ConfigureAwait(false);
        _lifetime.StopApplication();
        try
        {
            await stopped.Task.WaitAsync(stopWithin, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The host of the test has not stopped in {stopWithin.TotalSeconds:0} s: a job or a service does not end.");
        }
    }

    /// <inheritdoc />
    public void Dispose() => inner.Dispose();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (inner is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            inner.Dispose();
        }
    }
}
