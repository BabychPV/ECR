using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// У відстежуваному дереві немає назв інфраструктури замовника: AD-домену,
/// поштового домену, продуктивних хостів і сервісних облікових записів.
/// </summary>
/// <remarks>
/// ⛔ Репозиторій публічний. Коміт <c>2e117b109</c> замінив ці назви
/// заглушками, а аудит 17.12 (C-2) знайшов у дереві ще залишки — тобто
/// чистка руками відстає від того, що дописують. Сторож стоїть тут, а не в
/// CI-скрипті, щоб спрацьовувати й локально, до пушу.
///
/// ⛔ Самі назви тут НЕ записані: список заборонених — це SHA-256 від
/// токенів у нижньому регістрі. Записати їх відкритим текстом означало б
/// опублікувати рівно те, від чого сторож захищає. Пароль старої книги в
/// список навмисно НЕ входить: хеш короткого пароля перебирається.
///
/// Як додати назву: порахувати
/// <c>SHA-256(UTF-8(назва.ToLowerInvariant()))</c> локально й дописати лише
/// хеш. Доменний префікс записується з бекслешем (<c>domain\</c>), поштовий
/// або веб-домен — як є (<c>host.tld</c>): токенізатор перевіряє і весь
/// токен, і кожен його доменний суфікс, і кожну частину між <c>.</c>/<c>-</c>.
///
/// Перевіряються відстежувані й нові невідкладені файли
/// (<c>git ls-files -co --exclude-standard</c>), двійкові пропускаються.
/// </remarks>
public sealed partial class CustomerInfrastructureLeakTests
{
    /// <summary>SHA-256 заборонених токенів (нижній регістр, UTF-8).</summary>
    private static readonly HashSet<string> Denied = new(StringComparer.Ordinal)
    {
        "0394ea319d7c8a5ed8f974ee866855120bf37d0713255d35bcedf630483117a4",
        "0bf5c0087cacd61783954ca51ff9eddce3161a3e7d74d0e16f6e7f14aa9af573",
        "13fb10b409b318383477a215ed3be4b595a1b78bd37f230f4968b9654ef1df8a",
        "160ed430f720cd2b1c0b6d831a6b2c7a845bc92def1bf28a7f85dfcf36b59be3",
        "16d513807008e6471ea9e826a4fb1fbe93c4eb5c3d95de76a14ad2f4a727f39f",
        "22b8f870139ef34d0f66414b287026f91c765356295855f7b2d62c85b86f9962",
        "92ca154bcf7d1e8019b90a894772bcad3c6a30ae84592bcb68a7e08e4edf59d4",
        "9848675549f7c067326b9353ba302807525ed00d665fde111fe99a5043df758f",
        "9b3ecd4566f1e46e236b1f069879f97bd2bb0f7390774c75dd27872cc657127f",
        "a6e9d0d7fb672b9b09f79e3054a4cb12869a76bdf6595f21ff29d8b6f76a3f80",
        "c3dddd7d788dc25081a9c394fd031c38ecbca30ba26858a5e64f55d6cf5d6f38",
        "c6795b5aaa67d57327c603fc181600d90dd046be14830287ace892aeaf823cac",
        "dc1ce02947fc74de73667e6d39b161468a5cf1889959e8b23f2da378829f7919",
        "f669448e1748df6e3d6dd7038e8b6bc9e3b00c63f714efe6272373c591f7ba17",
        "f671ed9b6535e3b61e40a5341f4ad1b131ca85a7aa4ad4ba754ba5fcf720f961",
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Дерево_не_містить_назв_інфраструктури_замовника()
    {
        var root = SourceTree.Root;
        var offenders = new List<string>();
        var cache = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var relative in TrackedFiles(root))
        {
            var path = Path.Combine(root, relative);
            if (!File.Exists(path) || IsBinary(path))
            {
                continue;
            }

            var number = 0;
            foreach (var line in File.ReadLines(path))
            {
                number++;
                if (Scan(line, Denied, cache))
                {
                    // ⛔ Лише файл і рядок — сам токен у повідомленні знову
                    // опинився б у публічному журналі CI.
                    offenders.Add($"{relative}:{number}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Знайдено назви інфраструктури замовника (замініть на <DOMAIN>\\, example.com чи нейтральну заглушку):"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("login FORBIDDEN\\svc-app", true)]
    [InlineData("mail ivanov@forbidden.invalid here", true)]
    [InlineData("https://ecr.Forbidden.invalid/path", true)]
    [InlineData("svc-host-badhost01 account", true)]
    [InlineData("`BADHOST01\\PI_ECR`", true)]
    [InlineData("forbidden without backslash or domain", false)]
    [InlineData("notbadhost01 and forbidden.invalidx", false)]
    public void Токенізатор_ловить_префікс_домен_суфікс_і_частини(string line, bool expected)
    {
        // Синтетичний список: «forbidden\», «forbidden.invalid», «badhost01».
        var denied = new HashSet<string>(StringComparer.Ordinal)
        {
            Hash("forbidden\\"), Hash("forbidden.invalid"), Hash("badhost01"),
        };

        Assert.Equal(expected, Scan(line, denied, new Dictionary<string, bool>(StringComparer.Ordinal)));
    }

    private static bool Scan(string line, HashSet<string> denied, Dictionary<string, bool> cache)
    {
        foreach (Match match in Token().Matches(line))
        {
            var token = match.Value.ToLowerInvariant();
            if (!cache.TryGetValue(token, out var hit))
            {
                hit = Variants(token).Any(v => denied.Contains(Hash(v)));
                cache[token] = hit;
            }

            if (hit)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Сам токен, він без бекслеша, його доменні суфікси й частини між <c>.</c>/<c>-</c>.</summary>
    private static IEnumerable<string> Variants(string token)
    {
        yield return token;

        var bare = token.TrimEnd('\\');
        if (bare.Length != token.Length)
        {
            yield return bare;
        }

        for (var dot = bare.IndexOf('.'); dot >= 0; dot = bare.IndexOf('.', dot + 1))
        {
            yield return bare[(dot + 1)..];
        }

        foreach (var part in bare.Split(['.', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            yield return part;
        }
    }

    private static string Hash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool IsBinary(string path)
    {
        Span<byte> head = stackalloc byte[8000];
        using var stream = File.OpenRead(path);
        var read = stream.Read(head);
        return head[..read].Contains((byte)0);
    }

    private static List<string> TrackedFiles(string root)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-c", "core.quotepath=off", "ls-files", "-z", "-co", "--exclude-standard" })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("git не запустився.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git ls-files: код {process.ExitCode}\n{stderr}");

        return stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>Літери й цифри; <c>.</c> і <c>-</c> — лише всередині; бекслеш одразу після — частина токена (доменний префікс).</summary>
    [GeneratedRegex(@"[A-Za-z0-9](?:[A-Za-z0-9.\-]*[A-Za-z0-9])?\\?")]
    private static partial Regex Token();
}
