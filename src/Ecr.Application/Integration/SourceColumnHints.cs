using Ecr.Domain.Enums;

namespace Ecr.Application.Integration;

/// <summary>
/// Імена колонок, за якими майстер «Add PI data» ПІДКАЗУЄ ролі колонок нового об'єкта джерела (no-hardcode-sources AC-1).
/// </summary>
/// <remarks>
/// ⛔ Людина 14.12: дані PI/AF — лише потоки даних, без хардкоду замовника в <c>src/</c>. Тому тут — лише стандартні
/// імена PI SQL Client / AF (<c>ID</c>, <c>StartTime</c>…), а власні імена вʼюх замовника (псевдоніми на кшталт
/// <c>ID AS …</c>) задає адміністратор ключами <c>Integration:SourceColumnHints:*</c> (через кому).
/// <para>
/// Це лише підказка до збереження: справжні ключ і ролі об'єкта — дані сутності джерела
/// (<c>ext.SourceEntityColumn</c>, <c>SourceEntity.KeyAttribute</c>), і читання йде за ними, а не за цими іменами.
/// </para>
/// </remarks>
/// <param name="Key">Кандидати ключової колонки в порядку пріоритету; береться перший наявний.</param>
/// <param name="Start">Імена колонки початку.</param>
/// <param name="End">Імена колонки кінця.</param>
/// <param name="ChangedAt">Імена колонки часу зміни.</param>
public sealed record SourceColumnHints(
    IReadOnlyList<string> Key,
    IReadOnlyList<string> Start,
    IReadOnlyList<string> End,
    IReadOnlyList<string> ChangedAt)
{
    /// <summary>Префікс ключів конфігурації.</summary>
    public const string Section = "Integration:SourceColumnHints";

    /// <summary>Ключ: кандидати ключової колонки (через кому, у порядку пріоритету).</summary>
    public const string KeyKey = "Integration:SourceColumnHints:Key";

    /// <summary>Ключ: імена колонки початку.</summary>
    public const string StartKey = "Integration:SourceColumnHints:Start";

    /// <summary>Ключ: імена колонки кінця.</summary>
    public const string EndKey = "Integration:SourceColumnHints:End";

    /// <summary>Ключ: імена колонки часу зміни.</summary>
    public const string ChangedAtKey = "Integration:SourceColumnHints:ChangedAt";

    /// <summary>Типові підказки: стандартні колонки вʼюх PI SQL Client (RTQP) — без імен замовника.</summary>
    public static SourceColumnHints Default { get; } = new(
        ["ID", "EventId", "EventFrameID", "ElementId"],
        ["StartTime"],
        ["EndTime"],
        ["Modified"]);

    /// <summary>
    /// Збирає підказки з рядків конфігурації; незадане чи порожнє значення — типове (<see cref="Default"/>).
    /// </summary>
    /// <param name="read">Читач значення за ключем (<c>IConfiguration</c> індексатор).</param>
    public static SourceColumnHints From(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        return new SourceColumnHints(
            List(read(KeyKey), Default.Key),
            List(read(StartKey), Default.Start),
            List(read(EndKey), Default.End),
            List(read(ChangedAtKey), Default.ChangedAt));
    }

    /// <summary>Роль за іменем колонки (без ключа); <c>null</c> — ім'я не з підказок.</summary>
    /// <param name="name">Ім'я колонки.</param>
    public SourceColumnRole? RoleOf(string name)
        => Has(Start, name) ? SourceColumnRole.Start
            : Has(End, name) ? SourceColumnRole.End
            : Has(ChangedAt, name) ? SourceColumnRole.ChangedAt
            : null;

    /// <summary>Чи ім'я — кандидат ключа.</summary>
    /// <param name="name">Ім'я колонки.</param>
    public bool IsKeyCandidate(string name) => Has(Key, name);

    private static bool Has(IReadOnlyList<string> names, string name)
        => names.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<string> List(string? value, IReadOnlyList<string> fallback)
    {
        var items = (value ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return items.Length > 0 ? items : fallback;
    }
}
