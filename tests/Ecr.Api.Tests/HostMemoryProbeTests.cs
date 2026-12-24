using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Measurement only (never merge): does a disposed test host stay in memory, and who holds it.</summary>
[Collection("SqlServer")]
public sealed class HostMemoryProbeTests(SqlServerFixture sql)
{
    private const long Mb = 1024 * 1024;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Disposed_hosts_are_collected()
    {
        var output = Environment.GetEnvironmentVariable("ECR_PROBE_OUT") ?? Path.Combine(Path.GetTempPath(), "host-memory.txt");
        void Say(string line) => File.AppendAllText(output, line + Environment.NewLine);

        Say(string.Create(CultureInfo.InvariantCulture,
            $"start serverGC={GCSettings.IsServerGC} latency={GCSettings.LatencyMode} cpus={Environment.ProcessorCount}"));

        var hosts = new List<(WeakReference Factory, WeakReference Provider)>();
        foreach (var target in new[] { 1, 5, 10, 20 })
        {
            while (hosts.Count < target)
            {
                hosts.Add(await RunHostAsync(sql).ConfigureAwait(true));
            }

            using var process = Process.GetCurrentProcess();
            process.Refresh();
            var before = GC.GetGCMemoryInfo();
            var line = string.Create(CultureInfo.InvariantCulture,
                $"n={target} BEFORE private={process.PrivateMemorySize64 / Mb} ws={process.WorkingSet64 / Mb} heap={GC.GetTotalMemory(false) / Mb} committed={before.TotalCommittedBytes / Mb} gen2={GC.CollectionCount(2)} aliveF={hosts.Count(h => h.Factory.IsAlive)} aliveP={hosts.Count(h => h.Provider.IsAlive)}");
            Say(line);
            Collect();
            process.Refresh();
            var after = GC.GetGCMemoryInfo();
            Say(string.Create(CultureInfo.InvariantCulture,
                $"n={target} AFTER  private={process.PrivateMemorySize64 / Mb} ws={process.WorkingSet64 / Mb} heap={GC.GetTotalMemory(true) / Mb} committed={after.TotalCommittedBytes / Mb} threads={process.Threads.Count} aliveF={hosts.Count(h => h.Factory.IsAlive)} aliveP={hosts.Count(h => h.Provider.IsAlive)}"));
        }

        // Timers and pooled sockets of a stopped host may need a moment: look once more after 30 s.
        await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(true);
        Collect();
        var alive = hosts.Select((h, i) => (h, i)).Where(x => x.h.Provider.IsAlive).Select(x => x.i).ToList();
        Say($"after 30 s alive providers: {string.Join(',', alive)} heap={GC.GetTotalMemory(true) / Mb}");

        // Every holder of one host, one after the other: the one just found is left out of the next walk.
        if (alive.Count > 1)
        {
            var index = alive[1];
            var known = new HashSet<object>(ReferenceEqualityComparer.Instance);
            for (var round = 0; round < 10; round++)
            {
                var (text, holder) = StaticPath.Find(hosts[index].Provider, known);
                Say($"holder {round + 1} of host {index}: {text}");
                if (holder is null || !known.Add(holder))
                {
                    break;
                }
            }
        }

        Say("types: " + StaticPath.Heaviest());

        // The numbers reach the log of the run only with a failure: this ref is a measurement and is never merged.
        Assert.Fail(await File.ReadAllTextAsync(output).ConfigureAwait(true));
    }

    private static void Collect()
    {
        for (var i = 0; i < 2; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        GC.Collect();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Factory, WeakReference Provider)> RunHostAsync(SqlServerFixture sql)
    {
        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();
        using var response = await client.GetAsync(new Uri("/health/db", UriKind.Relative)).ConfigureAwait(false);
        return (new WeakReference(app), new WeakReference(app.Services));
    }

    /// <summary>Breadth-first walk from every static field: the shortest chain of fields to an object, and bytes by type.</summary>
    private static class StaticPath
    {
        private const int Limit = 6_000_000;
        private static readonly Dictionary<Type, FieldInfo[]> Fields = [];

        public static (string Text, object? Holder) Find(WeakReference target, HashSet<object> known)
        {
            var found = "none (or a thread, a handle, a thread static)";
            object? holder = null;
            Walk(
                (value, chain) =>
                {
                    if (!ReferenceEquals(value, target.Target))
                    {
                        return false;
                    }

                    var links = chain();
                    var timer = links.FindLastIndex(l => l.Value.GetType().Name == "TimerQueueTimer");
                    var from = timer >= 0 ? timer + 1 : Math.Min(1, links.Count - 1);
                    holder = links.Count > 1 ? links[from].Value : null;
                    found = string.Join(
                        Environment.NewLine + "    -> ",
                        links.Skip(timer >= 0 ? timer : 0).Select(l => $"{l.Via} : {l.Value.GetType()}"));
                    return true;
                },
                known);
            return (found, holder);
        }

        public static string Heaviest()
        {
            var sizes = new Dictionary<string, (long Bytes, int Count)>(StringComparer.Ordinal);
            var total = Walk((value, _) =>
            {
                long bytes = value switch
                {
                    string s => 22 + (2L * s.Length),
                    byte[] b => 24 + b.Length,
                    Array a => 24 + (8L * a.Length),
                    _ => 24 + (8L * FieldsOf(value.GetType()).Length),
                };
                var name = value.GetType().ToString();
                sizes.TryGetValue(name, out var sum);
                sizes[name] = (sum.Bytes + bytes, sum.Count + 1);
                return false;
            }, []);
            var text = new StringBuilder().Append(CultureInfo.InvariantCulture, $"objects={total}");
            foreach (var (name, sum) in sizes.OrderByDescending(x => x.Value.Bytes).Take(25))
            {
                text.AppendLine().Append(CultureInfo.InvariantCulture, $"  {sum.Bytes / 1024,8} KB {sum.Count,8} {name}");
            }

            return text.ToString();
        }

        private static int Walk(Func<object, Func<List<(string Via, object Value)>>, bool> visit, HashSet<object> known)
        {
            var parents = new Dictionary<object, (object? Parent, string Via)>(ReferenceEqualityComparer.Instance);
            var queue = new Queue<object>();
            void Push(object? value, object? parent, string via)
            {
                if (value is null or WeakReference or Pointer or Type or MemberInfo or Assembly or Module
                    || value.GetType().Name.StartsWith("WeakReference", StringComparison.Ordinal)
                    || parents.Count >= Limit || known.Contains(value))
                {
                    return;
                }

                if (value.GetType().IsValueType || parents.TryAdd(value, (parent, via)))
                {
                    if (value.GetType().IsValueType)
                    {
                        Expand(value, parent, via);
                        return;
                    }

                    queue.Enqueue(value);
                }
            }

            void Expand(object value, object? owner, string prefix)
            {
                var type = value.GetType();
                if (type.IsPrimitive || type.IsEnum || value is decimal or DateTime or Guid or string)
                {
                    return;
                }

                foreach (var field in FieldsOf(type))
                {
                    object? child;
                    try
                    {
                        child = field.GetValue(value);
                    }
                    catch (Exception e) when (e is NotSupportedException or TargetException or FieldAccessException or InvalidOperationException)
                    {
                        continue;
                    }

                    Push(child, owner, prefix.Length == 0 ? field.Name : $"{prefix}.{field.Name}");
                }
            }

            foreach (var type in AppDomain.CurrentDomain.GetAssemblies().SelectMany(TypesOf))
            {
                if (type.ContainsGenericParameters || type == typeof(StaticPath))
                {
                    continue;
                }

                foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.IsLiteral || Skip(field.FieldType))
                    {
                        continue;
                    }

                    try
                    {
                        Push(field.GetValue(null), null, $"{type.FullName}.{field.Name}");
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        continue;
                    }
                }
            }

            while (queue.TryDequeue(out var value))
            {
                List<(string Via, object Value)> Chain()
                {
                    var parts = new List<(string Via, object Value)>();
                    object? at = value;
                    while (at is not null)
                    {
                        var (parent, via) = parents[at];
                        parts.Add((via, at));
                        at = parent;
                    }

                    parts.Reverse();
                    return parts;
                }

                if (visit(value, Chain))
                {
                    return parents.Count;
                }

                if (value is Array array)
                {
                    var element = value.GetType().GetElementType()!;
                    if (element.IsPrimitive || element.IsPointer || element == typeof(string))
                    {
                        if (element == typeof(string))
                        {
                            foreach (var item in array)
                            {
                                Push(item, value, "[]");
                            }
                        }

                        continue;
                    }

                    if (Skip(element))
                    {
                        continue;
                    }

                    foreach (var item in array)
                    {
                        Push(item, value, "[]");
                    }

                    continue;
                }

                Expand(value, value, string.Empty);
            }

            return parents.Count;
        }

        private static bool Skip(Type type) =>
            type.IsPointer || type.IsByRefLike || type.IsPrimitive || type.IsEnum || type.IsFunctionPointer;

        private static IEnumerable<Type> TypesOf(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                return e.Types.OfType<Type>();
            }
        }

        private static FieldInfo[] FieldsOf(Type type)
        {
            if (Fields.TryGetValue(type, out var known))
            {
                return known;
            }

            var all = new List<FieldInfo>();
            for (var at = type; at is not null && at != typeof(object); at = at.BaseType)
            {
                all.AddRange(at.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .Where(f => !Skip(f.FieldType)));
            }

            return Fields[type] = [.. all];
        }
    }
}
