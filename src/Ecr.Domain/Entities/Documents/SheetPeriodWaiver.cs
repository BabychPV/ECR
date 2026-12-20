using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Documents;

/// <summary>
/// ✎ project-window (план 12.12, етап 7, §10.2, уточнення людини 2): дія «не подається» — аркуш (або весь документ) за
/// період (або весь рік проєкту) знято з очікування (<c>doc.SheetPeriodWaiver</c>).
/// </summary>
/// <remarks>
/// <para>
/// Знятий з очікування аркуш не блокує готовність року до архіву й окремо лічиться у зведенні кампанії (не «прострочено»).
/// Діє лише на аркуш, який НЕ подано (чернетка, без рядка стану, відхилено): поданий чи погоджений аркуш лишається своїм
/// станом, і зняти його з очікування не можна (відмову дає обробник за станом аркуша).
/// </para>
/// <para>
/// ⚠ Скасовувана: <see cref="Revoke"/> лишає рядок доказом (хто й коли зняв і повернув), а не видаляє його.
/// </para>
/// </remarks>
public sealed class SheetPeriodWaiver : Entity<int>
{
    /// <summary>Найбільша довжина причини — як у винятку «місяць відкрито для документа».</summary>
    public const int MaxReasonLength = 400;

    private SheetPeriodWaiver() { }

    /// <summary>Документ.</summary>
    public long DocumentId { get; private set; }

    /// <summary>Рядок складу документа (<c>doc.DocumentSheet.Id</c>, копія аркуша — свій рядок); <c>null</c> — увесь документ.</summary>
    public long? DocumentSheetId { get; private set; }

    /// <summary>Період (<c>PeriodKey</c>, РРРРММ); <c>null</c> — усі періоди проєкту (весь рік).</summary>
    public int? PeriodKeyValue { get; private set; }

    /// <summary>Причина; обов'язкова.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>Хто зняв з очікування.</summary>
    public int CreatedByUserId { get; private set; }

    /// <summary>Коли (UTC).</summary>
    public DateTime CreatedAt { get; private set; }

    /// <summary>Коли скасовано (UTC); <c>null</c> — діє.</summary>
    public DateTime? RevokedAt { get; private set; }

    /// <summary>Хто скасував; <c>null</c> — не скасовано.</summary>
    public int? RevokedByUserId { get; private set; }

    /// <summary>Версія рядка.</summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>Чи діє.</summary>
    public bool IsActive => RevokedAt is null;

    /// <summary>Знімає аркуш (документ) з очікування за період (рік).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="documentSheetId">Рядок складу; <c>null</c> — увесь документ.</param>
    /// <param name="periodKey">Період; <c>null</c> — увесь рік.</param>
    /// <param name="reason">Причина; обов'язкова.</param>
    /// <param name="userId">Хто знімає.</param>
    /// <param name="utcNow">Момент.</param>
    /// <exception cref="DomainException"><c>ECR-PRD-0422</c> — причина порожня чи задовга.</exception>
    public static SheetPeriodWaiver Create(
        long documentId, long? documentSheetId, int? periodKey, string reason, int userId, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainException(
                "ECR-PRD-0422", "The waiver reason is required.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRD-0422.waiverReasonRequired" });
        }

        var trimmed = reason.Trim();
        if (trimmed.Length > MaxReasonLength)
        {
            throw new DomainException(
                "ECR-PRD-0422", $"The reason is longer than {MaxReasonLength} characters.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0422.waiverReasonTooLong",
                    ["max"] = MaxReasonLength,
                });
        }

        return new SheetPeriodWaiver
        {
            DocumentId = documentId,
            DocumentSheetId = documentSheetId,
            PeriodKeyValue = periodKey,
            Reason = trimmed,
            CreatedByUserId = userId,
            CreatedAt = utcNow,
        };
    }

    /// <summary>Чи охоплює зняття аркуш <paramref name="documentSheetId"/> за період <paramref name="periodKey"/>.</summary>
    /// <param name="documentSheetId">Рядок складу.</param>
    /// <param name="periodKey">Період.</param>
    public bool Covers(long documentSheetId, int periodKey)
        => IsActive
           && (DocumentSheetId is null || DocumentSheetId == documentSheetId)
           && (PeriodKeyValue is null || PeriodKeyValue == periodKey);

    /// <summary>Скасовує зняття: аркуш знову очікується.</summary>
    /// <param name="utcNow">Момент.</param>
    /// <param name="userId">Хто скасовує.</param>
    /// <remarks>Повторне скасування нічого не змінює: перша відмітка — доказ.</remarks>
    public void Revoke(DateTime utcNow, int userId)
    {
        if (RevokedAt is not null)
        {
            return;
        }

        RevokedAt = utcNow;
        RevokedByUserId = userId;
    }
}
