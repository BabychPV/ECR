// tests/Ecr.Calculations.Tests/Scripting/FlertCatalogs.cs
using Ecr.MethodologyScriptMigration.Flaring;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// Каталоги FLERT для тестів (рішення людини 10.12: реальні формули, константи й рядки факелів у публічний репозиторій не йдуть):
/// <see cref="Example"/> — вигаданий каталог <c>tools/flert/example</c> (CI, завжди); <see cref="Local"/> — реальний каталог із теки
/// поза git (<c>ECR_FLERT_LEGACY_DIR</c>, типово <c>C:\EcrData\flert-legacy</c>), лише на машині, де він є.
/// </summary>
internal static class FlertCatalogs
{
    /// <summary>Ім'я вигаданого каталогу в даних теорій.</summary>
    public const string ExampleName = "example";

    /// <summary>Ім'я локального (реального) каталогу в даних теорій.</summary>
    public const string LocalName = "local";

    private static readonly Lazy<FlertCatalog> LazyExample = new(() => FlertCatalog.Load(Path.Combine(AppContext.BaseDirectory, "FlertExample")));

    /// <summary>Вигаданий каталог (копія <c>tools/flert/example</c> у теці збірки тестів).</summary>
    public static FlertCatalog Example => LazyExample.Value;

    /// <summary>Тека реального каталогу (може не існувати: CI, чужа машина).</summary>
    public static string LocalDirectory => FlertMethodologies.ResolveDirectory(null);

    /// <summary>Реальний каталог; теки немає — <see cref="FlertCatalogMissingException"/> (тест, який його просить, червоний, не пропущений).</summary>
    public static FlertCatalog Local => FlertCatalog.Load(LocalDirectory);

    /// <summary>Каталог за ім'ям з даних теорії.</summary>
    /// <param name="name"><see cref="ExampleName"/> або <see cref="LocalName"/>.</param>
    public static FlertCatalog ByName(string name) => name == LocalName ? Local : Example;

    /// <summary>Вигаданий каталог завжди; реальний — коли його тека є на цій машині.</summary>
    public static IReadOnlyList<string> Available()
        => Directory.Exists(LocalDirectory) ? [ExampleName, LocalName] : [ExampleName];

    /// <summary><see cref="Available"/> для <c>MemberData</c>.</summary>
    public static TheoryData<string> Names() => [.. Available()];
}
