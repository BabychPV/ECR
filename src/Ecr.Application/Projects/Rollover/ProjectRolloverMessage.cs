// src/Ecr.Application/Projects/Rollover/ProjectRolloverMessage.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Errors;
using Ecr.Application.Ports;

namespace Ecr.Application.Projects.Rollover;

/// <summary>Пояснення рядка переходу року для читача: ключ каталогу з параметрами і запасний текст.</summary>
/// <param name="Key">Ключ каталогу; <c>null</c> — старий рядок із готовим текстом (до 15.12).</param>
/// <param name="Params">Підстановки <c>{name}</c>.</param>
/// <param name="Text">Запасний текст англійською (для старого рядка — збережений як є).</param>
public sealed record ProjectRolloverMessageText(string? Key, IReadOnlyDictionary<string, string>? Params, string? Text);

/// <summary>
/// ✎ project-window (15.12, рішення власника): пояснення рядка переходу року (<c>doc.ProjectRollover.Message</c>)
/// пишеться не готовим текстом, а конвертом <see cref="StoredMessage"/> (ключ каталогу + параметри); клієнт показує
/// текст мовою читача за <c>messageKey</c>, а <c>message</c> — запасний англійський текст.
/// </summary>
/// <remarks>
/// ⚠ Історичні рядки (готовий англійський текст, записаний до цієї зміни) не переписуються: <see cref="Read"/> віддає їх
/// як є, без ключа. Ключі — у сіді <c>PROJECTS-rollover-ui.sql</c> (en/ru/kz); <see cref="Fallbacks"/> — ті самі
/// англійські шаблони, тож запасний текст нового рядка збігається з колишнім готовим текстом.
/// </remarks>
public static partial class ProjectRolloverMessage
{
    /// <summary>Не перенесено прив'язок потоків (правило «один потік — один об'єкт»).</summary>
    public const string StreamBindingsSkippedKey = "projects.rollover.message.streamBindingsSkipped";

    /// <summary>Записи «проєкт-джерело» на новий рік уже були.</summary>
    public const string SourceProjectsSkippedKey = "projects.rollover.message.sourceProjectsSkipped";

    /// <summary>Обидва попередні пояснення разом.</summary>
    public const string BothSkippedKey = "projects.rollover.message.bothSkipped";

    /// <summary>Наступника вже створено вручну.</summary>
    public const string ManualExistsKey = "projects.rollover.message.manualExists";

    /// <summary>Код наступника вже зайнятий.</summary>
    public const string CodeTakenKey = "projects.rollover.message.codeTaken";

    /// <summary>Код наступника не відповідає правилу коду проєкту.</summary>
    public const string CodeInvalidKey = "projects.rollover.message.codeInvalid";

    /// <summary>F250: the periods of the project have no place for the month columns of its template.</summary>
    public const string MonthColumnsNeedMonthsKey = "projects.rollover.message.monthColumnsNeedMonths";

    /// <summary>Англійські шаблони (ті самі, що en-рядки сіда) — запасний текст.</summary>
    public static readonly IReadOnlyDictionary<string, string> Fallbacks = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [StreamBindingsSkippedKey] = "Stream bindings not copied (one stream - one object rule): {streams}",
        [SourceProjectsSkippedKey] = "Source-project records for the new year already present (unchanged): {sources}",
        [BothSkippedKey] = "Stream bindings not copied (one stream - one object rule): {streams}; "
                           + "Source-project records for the new year already present (unchanged): {sources}",
        [ManualExistsKey] = "A next-year project already exists (created manually)",
        [CodeTakenKey] = "Code {code} is already in use: the next-year project seems to exist",
        [CodeInvalidKey] = "Code {code} does not follow the project code rule",
        [MonthColumnsNeedMonthsKey] =
            "No next-year project: template {templateCode} {version} has columns for single months, but the periods of the project are quarters or "
            + "periods of its own, and nobody can say which of its months such a period would put into them. Create a project of months for the next "
            + "year, or take a template without month columns.",
    };

    /// <summary>Пояснення після створення: лише те, що НЕ перенесено; <c>null</c> — перенесено все.</summary>
    /// <param name="copied">Що перенесено.</param>
    public static string? ForCopy(ProjectRolloverCopy copied)
    {
        ArgumentNullException.ThrowIfNull(copied);

        var streams = ("streams", (object?)copied.StreamBindingsSkipped);
        var sources = ("sources", (object?)copied.SourceProjectsSkipped);
        return (copied.StreamBindingsSkipped > 0, copied.SourceProjectsSkipped > 0) switch
        {
            (true, true) => StoredMessage.Encode(BothSkippedKey, streams, sources),
            (true, false) => StoredMessage.Encode(StreamBindingsSkippedKey, streams),
            (false, true) => StoredMessage.Encode(SourceProjectsSkippedKey, sources),
            _ => null,
        };
    }

    /// <summary>Наступника вже створено вручну.</summary>
    public static string ManualExists() => StoredMessage.Encode(ManualExistsKey);

    /// <summary>Код наступника зайнятий.</summary>
    /// <param name="code">Код.</param>
    public static string CodeTaken(string? code) => StoredMessage.Encode(CodeTakenKey, ("code", code));

    /// <summary>Код наступника не відповідає правилу.</summary>
    /// <param name="code">Код.</param>
    public static string CodeInvalid(string? code) => StoredMessage.Encode(CodeInvalidKey, ("code", code));

    /// <summary>The periods of the project have no place for the month columns of its template.</summary>
    /// <param name="misfit">The version that does not fit.</param>
    public static string MonthColumnsNeedMonths(TemplateVersionName misfit)
    {
        ArgumentNullException.ThrowIfNull(misfit);

        return StoredMessage.Encode(MonthColumnsNeedMonthsKey, ("templateCode", misfit.TemplateCode), ("version", misfit.Version));
    }

    /// <summary>Збережене пояснення → ключ, параметри і запасний текст; старий готовий текст — як є, без ключа.</summary>
    /// <param name="stored">Вміст <c>doc.ProjectRollover.Message</c>.</param>
    public static ProjectRolloverMessageText Read(string? stored)
    {
        if (stored is null || !JobProgressMessageCodec.TryDecode(stored, out var envelope))
        {
            return new ProjectRolloverMessageText(null, null, stored);
        }

        var parameters = envelope.Params ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var text = Fallbacks.TryGetValue(envelope.Key, out var template)
            ? Placeholder().Replace(
                template, m => parameters.TryGetValue(m.Groups[1].Value, out var value) ? value : m.Value)
            : string.Join(
                "; ",
                new[] { envelope.Key }.Concat(parameters.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Key}={p.Value}"))));
        return new ProjectRolloverMessageText(envelope.Key, envelope.Params, text);
    }

    [GeneratedRegex(@"\{(\w+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
