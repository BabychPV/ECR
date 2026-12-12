// src/Ecr.Api/Security/LoginFailureThrottle.cs

using System.Text;
using Ecr.Application.Security;

namespace Ecr.Api.Security;

/// <summary>
/// Межа невдалих входів на пару «ім'я входу + адреса клієнта» (WEB-1, аудит 2026-12).
/// </summary>
/// <remarks>
/// ⛔ Було: блокування запису (<c>ФВ-6.4a</c>) рахувало хибні паролі з УСІХ адрес разом, тож анонім п'ятьма запитами
/// зачиняв чужий запис на 15 хв — і повторював це безкінечно. Тепер першою спрацьовує ця межа: одна адреса має
/// <see cref="FailuresPerWindow"/> спроб на ім'я за <see cref="Window"/>, далі — <c>429 ECR-AUTH-0429</c> з
/// <c>Retry-After</c>, та сама відповідь, що й межа частоти за адресою. Законний власник з іншої адреси входить далі;
/// блокування самого запису лишається страховкою від підбору з багатьох адрес на вищому порозі
/// (<see cref="LoginHandler.AccountLockThreshold"/>).
///
/// ⚠ Межа діє ОДНАКОВО на будь-яке ім'я — існуюче чи ні, — і спрацьовує ДО пошуку запису: інакше 429 на п'ятій
/// спробі сам казав би «таке ім'я є». Спроба резервується ДО перевірки пароля (як AN-90 у сховищі): пачка паралельних
/// запитів не проходить «ще не вичерпано» вся разом. Успішний вхід знімає лічильник пари.
///
/// ⚠ Лічильник у пам'яті процесу, бо схема без міграції цього не тримає (WEB-1 «без міграції»): перезапуск його
/// скидає, а на кількох вузлах за балансувальником межа діє на кожному окремо (N вузлів — до N × межа спроб з
/// адреси). Загальну стелю тримає блокування запису в БАЗІ — воно спільне для всіх вузлів.
///
/// ⚠ Розмір обмежений (<see cref="MaxTrackedKeys"/>): переповнений словник спершу чиститься від прострочених
/// записів (не частіше за раз на <see cref="SweepInterval"/>), а якщо й далі повний — НОВА пара не відстежується
/// (відкрито, а не закрито): закрита відмова дала б нападникові, що заповнив словник, спосіб відрізати вхід усім.
/// Страховкою тоді лишається те саме блокування запису в базі.
/// </remarks>
/// <param name="clock">Годинник; <c>null</c> — системний.</param>
public sealed class LoginFailureThrottle(TimeProvider? clock = null)
{
    /// <summary>Скільки невдалих входів дозволено парі «ім'я + адреса» за вікно.</summary>
    /// <remarks>
    /// Те саме число, що <c>MaxFailedAttempts</c> політики за замовчуванням: межа однакова для всіх імен, тож
    /// читати її з політики конкретного запису не можна (запис ще не знайдено — і не має бути знайдено).
    /// </remarks>
    public const int FailuresPerWindow = 5;

    /// <summary>Скільки пар відстежується щонайбільше.</summary>
    public const int MaxTrackedKeys = 50_000;

    /// <summary>Вікно межі — те саме, що тривалість блокування за замовчуванням.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <summary>Як часто щонайбільше чистити переповнений словник (чистка — повний прохід під замком).</summary>
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, (DateTimeOffset Start, int Count)> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    /// <summary>Скільки пар зараз відстежується (для перевірки, що словник не росте без меж).</summary>
    public int TrackedKeys
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Резервує спробу входу для пари; <c>false</c> — межу вичерпано.</summary>
    /// <param name="userName">Ім'я входу, як його надіслав клієнт.</param>
    /// <param name="addressKey">Ключ адреси клієнта (<see cref="ForwardedClientAddress.KeyOf"/>).</param>
    /// <param name="retryAfter">Коли пара знову отримає спроби (лише при <c>false</c>).</param>
    public bool TryReserve(string userName, string addressKey, out TimeSpan retryAfter)
    {
        var key = KeyOf(userName, addressKey);
        var now = _clock.GetUtcNow();
        retryAfter = TimeSpan.Zero;

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && now - entry.Start < Window)
            {
                if (entry.Count >= FailuresPerWindow)
                {
                    retryAfter = entry.Start + Window - now;
                    return false;
                }

                _entries[key] = (entry.Start, entry.Count + 1);
                return true;
            }

            if (!_entries.ContainsKey(key) && _entries.Count >= MaxTrackedKeys && !TrySweep(now))
            {
                return true;
            }

            _entries[key] = (now, 1);
            return true;
        }
    }

    /// <summary>Знімає лічильник пари після УСПІШНОГО входу.</summary>
    /// <param name="userName">Ім'я входу.</param>
    /// <param name="addressKey">Ключ адреси клієнта.</param>
    public void Reset(string userName, string addressKey)
    {
        var key = KeyOf(userName, addressKey);
        lock (_gate)
        {
            _entries.Remove(key);
        }
    }

    /// <summary>Ключ пари: нормалізоване ім'я + адреса.</summary>
    /// <remarks>
    /// ⚠ Ім'я зводиться не тонше, ніж його порівнює база (регістр, ширина символів, кінцеві пропуски — типова
    /// колація бази <c>*_CI_AS</c> їх не розрізняє): інакше <c>Petrenko</c>, <c>PETRENKO</c> і <c>ｐｅｔｒｅｎｋｏ</c> були б трьома
    /// парами з повною межею кожна, а база знайшла б той самий запис. Довжина обрізається одразу за межею колонки:
    /// довше ім'я не належить жодному запису, а ключ на мегабайт — це пам'ять, яку нападник наповнює безкоштовно.
    /// </remarks>
    internal static string KeyOf(string userName, string addressKey)
    {
        var name = userName.Length > LoginHandler.UserNameMaxLength + 1
            ? userName[..(LoginHandler.UserNameMaxLength + 1)]
            : userName;

        try
        {
            name = name.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            // Непарний сурогат — нормалізувати нічого; ключ лишається сирим іменем.
        }

        return name.Trim().ToUpperInvariant() + "\n" + addressKey;
    }

    /// <summary>Прибирає прострочені пари; <c>true</c> — місце з'явилось.</summary>
    private bool TrySweep(DateTimeOffset now)
    {
        if (now - _lastSweep < SweepInterval)
        {
            return false;
        }

        _lastSweep = now;
        foreach (var stale in _entries.Where(e => now - e.Value.Start >= Window).Select(e => e.Key).ToList())
        {
            _entries.Remove(stale);
        }

        return _entries.Count < MaxTrackedKeys;
    }
}
