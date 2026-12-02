using System.Collections;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Ecr.Api.Startup;

/// <summary>
/// PT2-2: кеш XML-коментарів OpenAPI будується ОДНИМ згенерованим методом на ~25 тис. записів; його кадр не
/// вміщається у стек потоку пулу Windows (1,5 МБ), і перший же <c>GET /openapi/v1.json</c> валив процес
/// (stack overflow). Тут кеш будується заздалегідь на потоці з великим стеком; далі згенерований код читає готове поле.
/// </summary>
public static partial class OpenApiXmlCommentWarmup
{
    /// <summary>Стек потоку прогріву. Проба: 1 МБ — переповнення, 2 МБ — успіх; 16 МБ — запас на ріст коментарів.</summary>
    public const int StackBytes = 16 * 1024 * 1024;

    /// <summary>Будує кеш коментарів збірки.</summary>
    /// <param name="assembly">Збірка з контролерами (<c>Ecr.Api</c>).</param>
    /// <returns>Число записів кешу; <c>-1</c> — згенерованого кешу в збірці не знайдено.</returns>
    public static int Run(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        // ⚠ Тип згенерований як `file static class XmlCommentCache`: ім'я має префікс файла, тому пошук — за закінченням.
        var cache = assembly.GetTypes()
            .SingleOrDefault(t => t.Name.EndsWith("XmlCommentCache", StringComparison.Ordinal))
            ?.GetProperty("Cache", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        if (cache is null)
        {
            return -1;
        }

        var count = 0;
        ExceptionDispatchInfo? failure = null;

        var thread = new Thread(
            () =>
            {
                try
                {
                    count = (cache.GetValue(null) as ICollection)?.Count ?? 0;
                }
#pragma warning disable CA1031 // Виняток переноситься у потік, що чекає, і кидається там.
                catch (Exception e)
#pragma warning restore CA1031
                {
                    failure = ExceptionDispatchInfo.Capture(e);
                }
            },
            StackBytes)
        {
            IsBackground = true,
            Name = "ecr-openapi-xml-warmup",
        };

        thread.Start();
        thread.Join();
        failure?.Throw();

        return count;
    }

    /// <summary>Попередження: згенерованого кешу не знайдено, прогрів пропущено.</summary>
    /// <param name="logger">Журнал застосунку.</param>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "OpenAPI: згенерований кеш XML-коментарів не знайдено — прогрів пропущено; перевірте /openapi/v1.json на Windows.")]
    public static partial void LogOpenApiXmlCommentCacheMissing(this ILogger logger);
}
