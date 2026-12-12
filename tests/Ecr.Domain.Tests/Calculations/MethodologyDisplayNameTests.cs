// tests/Ecr.Domain.Tests/Calculations/MethodologyDisplayNameTests.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.Calculations;

/// <summary>
/// ✎ AZ-8: назву й групу методології бачить погоджувач — невидимі символи (керування <c>Cc</c>, форматування <c>Cf</c>:
/// U+202E, U+2066, нульова ширина; роздільники рядка/абзацу) у них не потрапляють; звичайні назви кирилицею, казахською
/// й латиницею з пробілами й розділовими знаками — як і раніше.
/// </summary>
/// <remarks>Мутація: прибрати <c>RequireVisibleName</c> з <c>Rename</c> чи перевірку з <c>SetGroup</c> — червоніють відповідні тести.</remarks>
public sealed class MethodologyDisplayNameTests
{
    private static Methodology New()
        => new(EcrCode.Create("ALPHA"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Alpha" }));

    public static TheoryData<string> Hidden => new()
    {
        "Flare\u202Egnirts",       // RIGHT-TO-LEFT OVERRIDE
        "Fla\u200Bre",             // ZERO WIDTH SPACE
        "Flare\u2066x\u2069",      // LEFT-TO-RIGHT ISOLATE … POP DIRECTIONAL ISOLATE
        "Fla\u00ADre",             // SOFT HYPHEN (Cf)
        "Fla\u0007re",             // BEL (Cc)
        "Fla\tre",                 // TAB усередині (Cc)
        "Flare\u2028line",         // LINE SEPARATOR (Zl)
    };

    [Theory]
    [MemberData(nameof(Hidden))]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-8")]
    public void Перейменування_з_невидимими_символами_відмовляє_і_назва_не_змінюється(string name)
    {
        var methodology = New();

        var refused = Assert.Throws<DomainException>(() => methodology.Rename(name));

        Assert.Equal("ECR-CALC-0422", refused.ErrorCode);
        Assert.Equal("err.ECR-CALC-0422.methodologyNameInvalidCharacters", refused.Details!["messageKey"]);
        Assert.Equal("Alpha", methodology.NameL10n.Values["en"]);
    }

    [Theory]
    [MemberData(nameof(Hidden))]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-8")]
    public void Група_з_невидимими_символами_відмовляє(string group)
    {
        var methodology = New();

        var refused = Assert.Throws<DomainException>(() => methodology.SetGroup(group));

        Assert.Equal("err.ECR-CALC-0422.methodologyGroupInvalidCharacters", refused.Details!["messageKey"]);
        Assert.Null(methodology.Group);
    }

    [Theory]
    [InlineData("Факельні установки — СГ (ГПЗ-2)")]
    [InlineData("Алау қондырғылары: №2, «Теңіз»")]
    [InlineData("  Flaring / SG, v2.1  ")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-8")]
    public void Звичайні_назви_й_групи_приймаються(string text)
    {
        var methodology = New();

        Assert.True(methodology.Rename(text));
        methodology.SetGroup(text);
        methodology.SetGroup(null);

        Assert.False(DisplayTextRules.HasHiddenCharacters(text));
        Assert.Equal(text.Trim(), methodology.NameL10n.Values["en"]);
    }
}
