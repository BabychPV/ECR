// src/Ecr.Application/Errors/StoredMessage.cs
using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Application.Errors;

/// <summary>
/// Текст для людини, який пишеться в БД фоновим потоком без мови читача: конверт <c>{"k":…,"p":{…}}</c> із ключем каталогу
/// (кодек <see cref="JobProgressMessageCodec"/>); мовою читача він стає при ЧИТАННІ
/// (<c>JobProgressMessageResolver</c>), а старі рядки з готовим текстом лишаються читабельними як є (✎ 25.11).
/// </summary>
public static class StoredMessage
{
    /// <summary>Конверт із ключем каталогу й параметрами (числа — інваріантною культурою).</summary>
    /// <param name="key">Ключ каталогу рядків.</param>
    /// <param name="parameters">Підстановки <c>{name}</c>; порожньо — без <c>p</c>.</param>
    /// <returns>Компактний JSON конверта.</returns>
    public static string Encode(string key, params (string Name, object? Value)[] parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(parameters);

        return JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            key,
            parameters.Length == 0
                ? null
                : parameters.ToDictionary(
                    p => p.Name,
                    p => Convert.ToString(p.Value, CultureInfo.InvariantCulture) ?? string.Empty,
                    StringComparer.Ordinal)));
    }
}