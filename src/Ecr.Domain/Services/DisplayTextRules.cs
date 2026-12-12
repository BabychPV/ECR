// src/Ecr.Domain/Services/DisplayTextRules.cs
using System.Globalization;

namespace Ecr.Domain.Services;

/// <summary>
/// ✎ AZ-8: назви, які людина бачить і за якими вирішує (погоджувач, адміністратор), — без невидимих символів.
/// </summary>
/// <remarks>
/// ⛔ <c>char.IsControl</c> ловить лише категорію <c>Cc</c>. Підміна вигляду назви йде через <c>Cf</c> — керування напрямком
/// (U+202E RIGHT-TO-LEFT OVERRIDE, U+2066…U+2069), нульова ширина (U+200B…U+200D, U+2060, U+FEFF), а також роздільники
/// рядка й абзацу (<c>Zl</c> U+2028, <c>Zp</c> U+2029), що ламають рядок у списку: «gnirts» читається як «string», дві
/// «однакові» назви різні. Тому правило — за КАТЕГОРІЯМИ Unicode, а не переліком символів (той самий підхід, що й у
/// <see cref="RegistryKeyNormalizer"/>).
/// </remarks>
public static class DisplayTextRules
{
    /// <summary>Чи є в тексті символ керування (<c>Cc</c>), форматування (<c>Cf</c>) чи роздільник рядка/абзацу.</summary>
    /// <param name="text">Текст; <c>null</c> — немає.</param>
    public static bool HasHiddenCharacters(string? text)
        => text is not null && text.Any(IsHidden);

    /// <summary>Невидимий символ — див. <see cref="HasHiddenCharacters"/>.</summary>
    /// <param name="c">Символ.</param>
    public static bool IsHidden(char c)
        => char.GetUnicodeCategory(c) is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator;
}
