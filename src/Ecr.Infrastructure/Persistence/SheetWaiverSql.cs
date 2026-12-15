using System.Globalization;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ project-window (етап 7, §10.2): ЄДИНИЙ текст SQL «аркуш×період знято з очікування» (<c>doc.SheetPeriodWaiver</c>) —
/// для зведення кампанії, календаря й готовності року до архіву.
/// </summary>
/// <remarks>
/// ⚠ <c>OUTER APPLY</c>, а не <c>EXISTS</c> у виразі: SQL Server не бере підзапит усередині агрегату (<c>SUM(CASE WHEN
/// EXISTS…)</c>, помилка 130). Діюче зняття (<c>RevokedAt IS NULL</c>) покриває рядок складу <c>s</c> документа <c>d</c> у
/// періоді, якщо воно на весь документ або на цей рядок і на весь рік або на цей період. Зняття діє лише на НЕ подане
/// (чернетка, без стану, відхилено) — умову стану ставить викликач.
/// </remarks>
internal static class SheetWaiverSql
{
    /// <summary>
    /// <c>OUTER APPLY</c>, що дає колонку <c>{alias}.Waived</c> (<c>1</c> — знято, <c>NULL</c> — ні).
    /// </summary>
    /// <param name="alias">Псевдонім результату.</param>
    /// <param name="sheet">Псевдонім <c>doc.DocumentSheet</c>.</param>
    /// <param name="document">Псевдонім <c>doc.Document</c>.</param>
    /// <param name="period">Вираз періоду (колонка чи параметр).</param>
    public static string OuterApply(string alias, string sheet, string document, string period)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"""
             OUTER APPLY (SELECT TOP (1) CAST(1 AS bit) AS Waived
                          FROM doc.SheetPeriodWaiver w
                          WHERE w.DocumentId = {document}.Id AND w.RevokedAt IS NULL
                            AND (w.DocumentSheetId IS NULL OR w.DocumentSheetId = {sheet}.Id)
                            AND (w.PeriodKey IS NULL OR w.PeriodKey = {period})) {alias}
             """);
}
