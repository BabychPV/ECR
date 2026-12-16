using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// <c>smoke.ps1 -ExistingDatabase -WindowsAdmin</c>: на копії live <c>bootstrap</c> вимкнено, тож вхід — Windows-обліковкою,
/// а працює сценарій під тимчасовим акаунтом <c>test-smoke-*</c> з випадковим паролем, який наприкінці блокується.
/// </summary>
/// <remarks>
/// Мутація (прогнано): прибрати блок блокування або повернути фіксований пароль оператора → тест червоний.
/// </remarks>
public sealed class SmokeWindowsAdminTempAccountTests
{
    private static string Script() => File.ReadAllText(Path.Combine(SourceTree.Root, "tools", "smoke.ps1"));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Windows_вхід_створює_тимчасовий_акаунт_випадковим_паролем_і_блокує_його()
    {
        var text = Script();

        Assert.Contains("/api/v1/login/windows", text, StringComparison.Ordinal);
        Assert.Contains("test-smoke-$stamp", text, StringComparison.Ordinal);
        Assert.Contains("initialPassword = $opIssued", text, StringComparison.Ordinal);
        Assert.Contains("/api/v1/users/$operatorUserId/lock", text, StringComparison.Ordinal);

        // Фіксовані паролі лишаються лише як умовчання режиму bootstrap; у Windows-режимі їх перекриває випадковий.
        var randomized = text.IndexOf("$opIssued = New-SmokePassword", StringComparison.Ordinal);
        var fixedDefault = text.IndexOf("$opIssued = 'Smk-Operator-2026!'", StringComparison.Ordinal);
        Assert.True(fixedDefault >= 0 && randomized > fixedDefault, "випадковий пароль має перекривати умовчання");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Наявна_база_дає_ролі_оператора_Document_ViewAll_бо_проєкт_у_режимі_власника_ховає_чужі_документи()
    {
        // Копія live: проєкт у режимі власника — без Document.ViewAll оператор не бачить жодного чужого документа
        // і крок «документ за відкритий період» падає «документів немає».
        var text = Script();
        var line = text.IndexOf("if ($ExistingDatabase) { $permissionCodes += ", StringComparison.Ordinal);
        Assert.True(line >= 0, "блок додаткових прав наявної бази зник");
        var block = text.Substring(line, text.IndexOf('\n', line) - line);
        Assert.Contains("Document.Reopen", block, StringComparison.Ordinal);
        Assert.Contains("Document.ViewAll", block, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Порт_перевіряється_на_вільність_до_старту_застосунку()
    {
        // Чужий застосунок на порту відповідає /health/live, і сценарій іде в чужу базу.
        var text = Script();
        var check = text.IndexOf("System.Net.Sockets.TcpListener", StringComparison.Ordinal);
        var start = text.IndexOf("Step 'старт застосунку'", StringComparison.Ordinal);
        Assert.True(check >= 0 && start > check, "перевірка вільного порту має передувати старту застосунку");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void WindowsAdmin_дозволяє_NTLM_лише_для_власного_процесу_бо_на_localhost_Kerberos_неможливий()
    {
        var text = Script();
        Assert.Contains("if ($WindowsAdmin) { $env:ECR_Auth__Negotiate__AllowNtlm = 'true' }", text, StringComparison.Ordinal);
        Assert.True(
            text.IndexOf("ECR_Auth__Negotiate__AllowNtlm", StringComparison.Ordinal)
            < text.IndexOf("Step 'старт застосунку'", StringComparison.Ordinal),
            "змінна має бути задана до старту застосунку");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Каталог_artifacts_створюється_до_логу_і_книги_бо_свіжий_worktree_його_не_має()
    {
        var text = Script();
        var create = text.IndexOf("New-Item -ItemType Directory -Force (Join-Path $root 'artifacts')", StringComparison.Ordinal);
        Assert.True(create >= 0 && create < text.IndexOf("smoke.api.log", StringComparison.Ordinal), "artifacts/ мусить існувати до логу");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Наявна_база_шукає_таблицю_запису_за_даними_без_жорстких_кодів_колонок()
    {
        var text = Script();
        Assert.Contains("columnCode = $numCol", text, StringComparison.Ordinal);
        Assert.Contains("columnCode = $textCol", text, StringComparison.Ordinal);
        Assert.DoesNotContain("columnCode = 'C2'", text, StringComparison.Ordinal);
        Assert.DoesNotContain("columnCode = 'C1'", text, StringComparison.Ordinal);
        Assert.Contains("workflowDisabled", text, StringComparison.Ordinal);
    }
}
