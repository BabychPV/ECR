using System.Reflection;
using System.Runtime.CompilerServices;

namespace Ecr.TestKit;

/// <summary>
/// The timers of the rate limiter in the request pipeline of a test host. The framework starts two (the global limiter and the
/// limiter of the policies) and stops neither with the host: the timer holds the limiter, the limiter holds the middleware, and that
/// holds the whole application. A service has one application per process; a test process starts hundreds, and each stays in memory.
/// </summary>
/// <remarks>
/// The framework gives no way to reach the limiters, so they are found through the fields of the pipeline. If a new version of the
/// framework changes these fields, nothing is found, and <c>DisposedHostsAreReleasedTests</c> says so.
/// </remarks>
public static class PipelineTimers
{
    private const string MiddlewareType = "Microsoft.AspNetCore.RateLimiting.RateLimitingMiddleware";
    private const string LimiterNamespace = "System.Threading.RateLimiting";
    private const string DelegateType = "Microsoft.AspNetCore.Http.RequestDelegate";

    /// <summary>The limiters of the pipeline that <paramref name="server"/> runs; dispose them after the host.</summary>
    /// <param name="server">The server of the host (its field leads to the pipeline).</param>
    public static IReadOnlyList<IDisposable> LimitersOf(object server)
    {
        ArgumentNullException.ThrowIfNull(server);

        var limiters = new List<IDisposable>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance) { server };
        var queue = new Queue<object>();
        queue.Enqueue(server);
        while (queue.TryDequeue(out var item))
        {
            if (item is Delegate step)
            {
                foreach (var call in step.GetInvocationList())
                {
                    if (call.Target is { } target && seen.Add(target))
                    {
                        queue.Enqueue(target);
                    }
                }

                continue;
            }

            var type = item.GetType();
            var fields = FieldsOf(type);
            if (type.FullName == MiddlewareType)
            {
                limiters.AddRange(fields
                    .Select(f => f.GetValue(item))
                    .OfType<IDisposable>()
                    .Where(v => v.GetType().Namespace == LimiterNamespace));
            }

            if (!LeadsOn(type, fields))
            {
                continue;
            }

            foreach (var field in fields.Where(f => !f.FieldType.IsValueType && f.FieldType != typeof(string)))
            {
                if (field.GetValue(item) is { } value && seen.Add(value))
                {
                    queue.Enqueue(value);
                }
            }
        }

        return limiters;
    }

    /// <summary>Only the links of the pipeline are followed: the server, closures and middleware; not services or caches.</summary>
    private static bool LeadsOn(Type type, FieldInfo[] fields)
        => type.Namespace is "Microsoft.AspNetCore.TestHost" or "Microsoft.AspNetCore.Hosting"
           || type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
           || Array.Exists(fields, f => f.FieldType.FullName == DelegateType);

    private static FieldInfo[] FieldsOf(Type type)
    {
        var fields = new List<FieldInfo>();
        for (var at = type; at is not null && at != typeof(object); at = at.BaseType)
        {
            fields.AddRange(at.GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        }

        return [.. fields];
    }
}
