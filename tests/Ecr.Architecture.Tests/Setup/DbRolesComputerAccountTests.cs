using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests.Setup;

/// <summary>
/// C-3 (аудит безпеки 17.12): <c>Invoke-EcrDbRoles.ps1</c> не видає ролі БД обліковому запису комп'ютера
/// (<c>ДОМЕН\ІМ'Я$</c>) мовчки, коли SQL Server віддалений, а служба — під LocalSystem/NetworkService/<c>NT SERVICE\*</c>.
/// </summary>
/// <remarks>
/// ⛔ Логін комп'ютера — це доступ до даних ECR для КОЖНОГО процесу сервера. Типово — відмова (і падіння дії MSI, якщо
/// іншого члена ролі немає); лише явне <c>DB_ALLOW_HOST_LOGIN=1</c> видає його — з рядком WARNING у журналі MSI.
/// Предмет — справжня функція <c>Resolve-Login</c> зі скрипту, виконана в PowerShell із підставними <c>Say</c> і
/// <c>Get-ComputerAccount</c>: сам скрипт потребує Windows, домену й SQL Server, а функцію перевіряємо на будь-якому раннері.
/// Мутація: прибрати гілку <c>-not $allowMachine</c> — випадки «без згоди» червоні.
/// </remarks>
public sealed partial class DbRolesComputerAccountTests
{
    private const string Computer = @"CORP\APP01$";

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("LocalSystem", false, false, "", 1)]
    [InlineData(@"NT AUTHORITY\NetworkService", false, false, "", 1)]
    [InlineData(@"NT SERVICE\EcrWorker", false, false, "", 1)]
    [InlineData("LocalSystem", false, true, Computer, 0)]
    [InlineData(@"NT SERVICE\EcrWorker", false, true, Computer, 0)]
    [InlineData(@"DOMAIN\ecr-svc$", false, false, @"DOMAIN\ecr-svc$", 0)]
    [InlineData("LocalSystem", true, false, @"NT AUTHORITY\SYSTEM", 0)]
    public async Task Обліковий_запис_комп_ютера_лише_за_явною_згодою(
        string account, bool local, bool allow, string expected, int refused)
    {
        var (code, stdout, stderr) = await Run(account, local, allow);

        Assert.True(code == 0, $"PowerShell: код {code}\n{stderr}\n{stdout}");
        Assert.Contains($"RESULT=[{expected}];REFUSED={refused}", stdout, StringComparison.Ordinal);
        Assert.Equal(refused == 1, stdout.Contains("is NOT granted for a remote SQL Server", StringComparison.Ordinal));
        Assert.Equal(allow && !local, stdout.Contains("WARNING: DB_ALLOW_HOST_LOGIN=1", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Без_іншого_члена_ролі_дія_падає_а_згода_приходить_шостим_аргументом()
    {
        var script = Script();

        Assert.Contains("[Parameter(Position = 5)] [string] $AllowComputerAccount", script, StringComparison.Ordinal);
        Assert.Contains("$allowMachine = $AllowComputerAccount -in @('1', 'true', 'True', 'yes')", script, StringComparison.Ordinal);

        // Відмова без іншого члена — до з'єднання з SQL і з кодом 1 (дія MSI Return="check" → відкат).
        var guard = script.IndexOf("if ($refused.Count -gt 0 -and $accounts.Count -eq 0) {", StringComparison.Ordinal);
        Assert.True(guard > 0, "немає перевірки «відмова без іншого члена ролі»");
        var exit = script.IndexOf("exit 1", guard, StringComparison.Ordinal);
        Assert.True(exit > guard && exit < script.IndexOf("$connection.Open()", StringComparison.Ordinal), "відмова має завершуватись exit 1 до з'єднання");
    }

    private static string Script()
        => File.ReadAllText(Path.Combine(SourceTree.Root, "installer", "Ecr.Installer", "DbRoles", "Invoke-EcrDbRoles.ps1"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);

    private static async Task<(int Code, string Stdout, string Stderr)> Run(string account, bool local, bool allow)
    {
        var function = ResolveLogin().Match(Script());
        Assert.True(function.Success, "Invoke-EcrDbRoles.ps1: не знайдено function Resolve-Login");

        string[] lines =
        [
            "$ErrorActionPreference = 'Stop'",
            "Set-StrictMode -Version Latest",
            "function Say([string] $text) { [Console]::Out.WriteLine($text) }",
            "function Get-ComputerAccount { '" + Computer + "' }",
            "$local = $" + (local ? "true" : "false"),
            "$machine = $null",
            "$allowMachine = $" + (allow ? "true" : "false"),
            "$refused = New-Object System.Collections.Generic.List[string]",
            function.Value,
            "$r = Resolve-Login '" + account.Replace("'", "''", StringComparison.Ordinal) + "' 'service EcrApi'",
            "[Console]::Out.WriteLine('RESULT=[' + $r + '];REFUSED=' + $refused.Count)",
        ];
        var harness = string.Join("\n", lines);

        var dir = Directory.CreateTempSubdirectory("ecr-dbroles-");
        try
        {
            var file = Path.Combine(dir.FullName, "harness.ps1");
            await File.WriteAllTextAsync(file, harness, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var start = new ProcessStartInfo(DeployScriptHarness.FindPowerShell())
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("PowerShell не запустився");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("PowerShell не завершився за 2 хв");
            }

            return (process.ExitCode, await stdout, await stderr);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    /// <summary>Від <c>function Resolve-Login</c> до першої закривної дужки в нульовій колонці.</summary>
    [GeneratedRegex(@"^function Resolve-Login\b.*?^\}", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex ResolveLogin();
}
