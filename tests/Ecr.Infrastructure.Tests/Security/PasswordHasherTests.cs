// tests/Ecr.Infrastructure.Tests/Security/PasswordHasherTests.cs
using System.Diagnostics;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>Хешування паролів локальних облікових записів (ФВ-6.5).</summary>
public sealed class PasswordHasherTests
{
    private const string Password = "Nordfield-2026-Winter!";

    private readonly PasswordHasher _hasher = new();

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.5")]
    public void Однаковий_пароль_дає_різні_хеші_через_різні_солі()
    {
        var first = _hasher.Hash(Password);
        var second = _hasher.Hash(Password);

        // ⚠ Без випадкової солі однакові паролі дають однакові рядки, і одного
        // погляду на sec.User досить, щоб побачити, у кого пароль той самий, —
        // а далі райдужна таблиця ламає обидва одразу.
        Assert.NotEqual(first, second);
        Assert.True(_hasher.Verify(Password, first));
        Assert.True(_hasher.Verify(Password, second));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Перевірка_виконується_за_сталий_час()
    {
        var hash = _hasher.Hash(Password);

        // Пароль тієї самої довжини, що відрізняється ПЕРШИМ символом: саме на
        // ньому ранній вихід дав би найбільшу економію.
        var wrong = string.Concat("X", Password.AsSpan(1));

        var (correct, incorrect) = FastestBoth(
            () => _hasher.Verify(Password, hash),
            () => _hasher.Verify(wrong, hash));

        Assert.False(_hasher.Verify(wrong, hash));

        // Похідна функція має відпрацювати ПОВНІСТЮ в обох випадках. Порівняння
        // хешів на її тлі — шум, і це і є мета: за часом відповіді не можна
        // сказати, скільки байтів угадано.
        var ratio = (double)Math.Max(correct, incorrect) / Math.Max(1, Math.Min(correct, incorrect));
        Assert.True(ratio < 3.0, $"Час перевірки залежить від правильності пароля: відношення {ratio:F2}.");
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void NeedsRehash_істинний_після_зміни_параметрів()
    {
        var current = _hasher.Hash(Password);
        Assert.False(_hasher.NeedsRehash(current));

        // Той самий формат, але ослаблені параметри — так виглядатиме рядок,
        // збережений до підняття вартості. Параметри лежать поруч із хешем саме
        // для того, щоб такий рядок можна було впізнати, а не мігрувати всіх.
        var parts = current.Split('.');
        var weaker = string.Join('.', parts[0], "1000", parts[2], parts[3]);

        Assert.True(_hasher.NeedsRehash(weaker));
        Assert.True(_hasher.Verify(Password, current));

        // Сміття теж «потребує перехешування»: інакше пошкоджений рядок тихо
        // лишився б назавжди.
        Assert.True(_hasher.NeedsRehash("не-хеш"));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.5")]
    public void D218_новий_хеш_має_200000_ітерацій_а_хеш_із_210000_перевіряється_за_збереженими_параметрами()
    {
        var fresh = _hasher.Hash(Password);
        Assert.Equal("200000", fresh.Split('.')[1]);

        // Формат {версія}.{ітерації}.{сіль}.{хеш}, зібраний вручну з 210 000.
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        var key = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
            Password, salt, 210_000, System.Security.Cryptography.HashAlgorithmName.SHA512, 64);
        var old = $"1.210000.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(key)}";

        Assert.True(_hasher.Verify(Password, old));
        Assert.False(_hasher.Verify(Password + "x", old));
        // Більше збережених ітерацій — не привід перехешовувати.
        Assert.False(_hasher.NeedsRehash(old));

        var weaker = $"1.100000.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(key)}";
        Assert.True(_hasher.NeedsRehash(weaker));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.11")]
    public void Пароль_не_потрапляє_в_текст_винятку()
    {
        var tooLong = new string('ж', 1024);

        var error = Assert.Throws<ArgumentException>(() => _hasher.Hash(tooLong));

        // ⛔ Ні повідомлення, ні стек не містять значення (ФВ-6.11). Виняток
        // потрапляє в лог і в трасування цілком, тому «показати, що прийшло»
        // тут дорівнює «записати пароль у файл».
        Assert.DoesNotContain(tooLong, error.ToString(), StringComparison.Ordinal);
        Assert.Contains("256", error.Message, StringComparison.Ordinal);

        // Зіпсований хеш — це false, а не виняток: інакше один пошкоджений
        // рядок у базі перетворив би вхід усіх на помилку сервера.
        Assert.False(_hasher.Verify(Password, "1.210000.не-base64.теж-ні"));
        Assert.False(_hasher.Verify(Password, string.Empty));
    }

    /// <summary>Найшвидші прогони двох дій, ЧЕРГУЮЧИ їх.</summary>
    /// <param name="first">Перша дія (правильний пароль).</param>
    /// <param name="second">Друга дія (неправильний пароль).</param>
    /// <remarks>
    /// ⛔ Саме МІНІМУМ, а не медіана. Тут стояла медіана п'яти замірів, і на
    /// зайнятій машині вона давала відношення 3.22 і 3.93 при межі 3.0 —
    /// тобто тест червонів від планувальника, а не від раннього виходу.
    /// Такий тест прибирають на третьому фальшивому падінні, і разом із ним
    /// прибирають єдину перевірку на атаку за часом.
    ///
    /// ⚠ Мінімум не послаблює перевірку, а підсилює її: витіснення потоку
    /// тільки ДОДАЄ час, тож найшвидший прогін — найближча оцінка справжньої
    /// вартості. Ранній вихід на неправильному паролі виявився б саме тут,
    /// і саме найяскравіше.
    ///
    /// ⛔ ЧЕРГУВАННЯ — друга половина того самого виправлення, і без неї
    /// мінімум не рятує. Доти п'ятнадцять замірів правильного пароля йшли
    /// ПІДРЯД, і лише потім п'ятнадцять неправильного: якщо раннер устиг
    /// пригальмувати між блоками, відношення мінімумів дорівнює гальмуванню, а
    /// не ранньому виходу. 2026-09-18 CI дав саме це — 3.12 при межі 3.0, на
    /// гілці, яка чіпала шляхи файлів БД і на Linux не змінювала нічого.
    ///
    /// ⚠ Чергування не послаблює перевірку: ранній вихід — властивість
    /// ОКРЕМОГО виклику, і від порядку викликів вона не залежить. Змінюється
    /// тільки те, що обидва виміри тепер бачать однакові умови.
    /// </remarks>
    private static (long First, long Second) FastestBoth(Func<bool> first, Func<bool> second)
    {
        // ⚠ Перші прогони викидаються: вони платять за JIT похідної функції, і
        // платить його лише той вимір, який ішов першим.
        first();
        second();

        var bestFirst = long.MaxValue;
        var bestSecond = long.MaxValue;

        for (var i = 0; i < 15; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            first();
            stopwatch.Stop();
            bestFirst = Math.Min(bestFirst, stopwatch.ElapsedTicks);

            stopwatch.Restart();
            second();
            stopwatch.Stop();
            bestSecond = Math.Min(bestSecond, stopwatch.ElapsedTicks);
        }

        return (bestFirst, bestSecond);
    }
}
