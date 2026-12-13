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
}
