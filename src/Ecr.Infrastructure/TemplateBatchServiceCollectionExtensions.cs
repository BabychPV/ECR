// src/Ecr.Infrastructure/TemplateBatchServiceCollectionExtensions.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure;

/// <summary>
/// Registration of the template batch recalculation (integ-recalc-template-batch). Its own extension, called by both hosts
/// right after <c>AddEcrInfrastructure</c> (the Api and the worker child, which runs the recalc lane).
/// </summary>
public static class TemplateBatchServiceCollectionExtensions
{
    /// <summary>Registers <see cref="ITemplateBatchRecalculationJob"/> and its settings.</summary>
    /// <param name="services">Services.</param>
    /// <param name="configuration">Configuration (<c>Jobs:Recalculation:TemplateBatch:*</c>).</param>
    public static IServiceCollection AddEcrTemplateBatchRecalculation(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton(TemplateBatchOptions.From(configuration));
        services.AddScoped<ITemplateBatchRecalculationJob, TemplateBatchRecalculationJob>();

        return services;
    }
}
