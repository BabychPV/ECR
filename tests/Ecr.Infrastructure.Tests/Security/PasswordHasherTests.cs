// tests/Ecr.Infrastructure.Tests/Security/PasswordHasherTests.cs
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>Хешування паролів локальних облікових записів (ФВ-6.5).</summary>
public sealed class PasswordHasherTests(ITestOutputHelper output)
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

    /// <summary>
    /// A wrong password costs as much as a right one: the whole derivation with the stored number of iterations is done for both, so the time of
    /// the answer does not say whether the password, or its length, was right.
    /// </summary>
    /// <remarks>
    /// Only time shows this, so the border has a reserve on both sides. Right against wrong (the former test, below 3 times) are two equal
    /// numbers, and a slow machine alone made 3.12, 3.22 and 3.93 of them. Here one password is checked against a hash of 200,000 iterations
    /// and one of 1,000: the work is 200 times as large, a check that answers without it takes the same time for both. The border is 14, near
    /// the middle of 1 and 200 in times (25.12 on GitHub: 188 to 193, and 1.0 without the work): the fastest of 15 rounds would have to be wrong 14 times to cross it from either side.
    /// </remarks>
    [Theory]
    [InlineData(Password)]
    // The same length, another first letter: a check that stops early would save the most here.
    [InlineData("Xordfield-2026-Winter!")]
    [InlineData("X")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.5")]
    public void Each_password_costs_all_stored_iterations(string password)
    {
        var (strong, weak) = (HashOf(200_000), HashOf(1_000));
        Assert.Equal(password == Password, _hasher.Verify(password, strong));
        Assert.Equal(password == Password, _hasher.Verify(password, weak));

        var ratio = CostRatio(() => _hasher.Verify(password, strong), () => _hasher.Verify(password, weak));

        output.WriteLine($"200,000 iterations take {ratio:F0} times as long as 1,000");
        Assert.True(ratio > DerivationBorder, $"200 times the iterations take only {ratio:F1} times as long: the derivation is not done.");
    }

    /// <summary>The control of the measurement above: an answer without the derivation is on the other side of the border.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void An_answer_without_the_derivation_is_seen()
    {
        var (strong, weak) = (HashOf(200_000), HashOf(1_000));

        var ratio = CostRatio(() => AnswersAtOnce("X", strong), () => AnswersAtOnce("X", weak));

        output.WriteLine($"without the derivation: {ratio:F1}");
        Assert.True(ratio < DerivationBorder, $"{ratio:F1}");

        // Reads the stored text and says no, as a check of the length first would.
        static bool AnswersAtOnce(string password, string hash) => Convert.FromBase64String(hash.Split('.')[3]).Length == password.Length;
    }

    /// <summary>
    /// The derived keys are compared by <see cref="CryptographicOperations.FixedTimeEquals"/>. No clock shows this: a comparison that stops at
    /// the first other byte saves nanoseconds of a derivation of many milliseconds, so the call itself is looked for in the compiled method.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.5")]
    public void The_keys_are_compared_in_fixed_time()
    {
        var calls = CallsOf(typeof(PasswordHasher).GetMethod(nameof(PasswordHasher.Verify))!);

        output.WriteLine(string.Join(", ", calls));
        Assert.Contains("CryptographicOperations.FixedTimeEquals", calls);
        Assert.Contains("Rfc2898DeriveBytes.Pbkdf2", calls);
        Assert.DoesNotContain(calls, c => c.EndsWith(".SequenceEqual", StringComparison.Ordinal));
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

    /// <summary>Near the geometric middle of 1 (no derivation) and 200 (all of it).</summary>
    private const double DerivationBorder = 14;

    private static string HashOf(int iterations)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(Password, salt, iterations, HashAlgorithmName.SHA512, 64);
        return $"1.{iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(key)}";
    }

    /// <summary>How many times longer the first takes: the fastest round of each, in turns, so that a slow moment of the machine meets both.</summary>
    private static double CostRatio(Func<bool> first, Func<bool> second)
    {
        // The first rounds pay for the compilation of the method.
        first();
        second();

        var (bestFirst, bestSecond) = (long.MaxValue, long.MaxValue);
        for (var i = 0; i < 15; i++)
        {
            bestFirst = Math.Min(bestFirst, Ticks(first));
            bestSecond = Math.Min(bestSecond, Ticks(second));
        }

        return (double)bestFirst / Math.Max(1, bestSecond);

        static long Ticks(Func<bool> action)
        {
            var start = Stopwatch.GetTimestamp();
            action();
            return Stopwatch.GetTimestamp() - start;
        }
    }

    /// <summary>Methods the compiled body calls, as "Type.Method".</summary>
    private static List<string> CallsOf(MethodInfo method)
    {
        var body = method.GetMethodBody()!.GetILAsByteArray()!;
        var calls = new List<string>();
        for (var i = 0; i + 4 < body.Length; i++)
        {
            // call and callvirt with a method token (MethodDef, MemberRef, MethodSpec) after them.
            var token = BitConverter.ToInt32(body, i + 1);
            if (body[i] is not (0x28 or 0x6F) || (token >> 24) is not (0x06 or 0x0A or 0x2B) || (token & 0xFFFFFF) == 0)
            {
                continue;
            }

            try
            {
                var called = method.Module.ResolveMethod(token)!;
                calls.Add($"{called.DeclaringType!.Name}.{called.Name}");
            }
            catch (ArgumentException)
            {
                // The bytes only look like a call.
            }
        }

        return calls;
    }
}
