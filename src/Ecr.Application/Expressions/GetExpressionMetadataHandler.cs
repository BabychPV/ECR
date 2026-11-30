using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Functions;

namespace Ecr.Application.Expressions;

/// <summary>
/// Усе, що редактор виразів мусить знати про мову, одним запитом
/// (<c>ФВ-9.15a</c>): склад функцій діалекту і символи, на які можна
/// послатися — <c>CST.</c>, <c>!</c>, <c>@</c>, <c>HDR.</c>.
/// </summary>
/// <remarks>
/// ⛔ Склад мови віддає СЕРВЕР, а не зашитий перелік у клієнті. Зашитий означав
/// би другу правду: додали функцію тут — редактор перестав би її знати, і
/// виглядало б це як помилка в тексті користувача, а не як застарілий клієнт.
///
/// ⚠ Один запит на всі чотири префікси, а не чотири. Автодоповнення викликають
/// на кожну крапку і кожен <c>@</c>; окремий похід на сервер за кожним
/// означав би, що перелік з'являється через мережу — тобто із затримкою, після
/// якої користувач уже дописав ім'я руками.
/// </remarks>
public sealed class GetExpressionMetadataHandler(
    ITemplateVersionStore versions,
    IMethodologyStore methodologies,
    IUnitCatalog unitCatalog,
    Security.IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    ISourceDocumentValues? sourceDocuments = null)
{
    /// <summary>Право на перелік символів мови (<c>02-contracts.md</c> §9).</summary>
    /// <remarks>
    /// ⛔ Як і перевірка виразу: <c>Calculation.View</c> як база, плюс
    /// <c>Template.View</c>, коли передано версію шаблону — перелік полів шапки
    /// є частиною структури.
    /// </remarks>
    public const string Permission = "Calculation.View";

    /// <summary>Повертає склад мови для діалекту й контексту.</summary>
    /// <param name="dialect">Діалект (<c>D-113</c>).</param>
    /// <param name="templateVersionId">Версія шаблону — джерело полів <c>HDR.</c>.</param>
    /// <param name="methodologyVersionId">Версія методології — джерело <c>CST.</c>, <c>!</c>, <c>@</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Функції діалекту і символи контексту.</returns>
    public async Task<ExpressionMetadataDto> HandleAsync(
        ExpressionDialect dialect,
        int? templateVersionId,
        int? methodologyVersionId,
        CancellationToken ct)
    {
        await Security.PermissionCheck
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ Режим версії потрібен ДО складання переліку: у
        // `NumericMode = Legacy` функції ярусу `Extension` не пропонуються
        // взагалі. Показати їх означало б запросити написати вираз, який
        // публікація відхилить (`ECR-CALC-0433`), — а редактор існує саме для
        // того, щоб цього не сталося.
        var mode = methodologyVersionId is { } modeVersionId
            ? await NumericModeAsync(modeVersionId, ct).ConfigureAwait(false)
            : (NumericMode?)null;

        // ⚠ Порядок за іменем, а не за порядком оголошення: перелік читає
        // людина, яка шукає функцію, а не той, хто його писав.
        var functions = Functions(dialect, mode);

        var catalogue = await unitCatalog.GetAsync(ct).ConfigureAwait(false);
        var unitById = catalogue.Units.Values.ToDictionary(u => u.Id, u => u.Code);

        var headers = templateVersionId is { } versionId
            ? await HeadersAsync(versionId, ct).ConfigureAwait(false)
            : [];

        var symbols = methodologyVersionId is { } methodologyId
            ? await methodologies.GetSymbolsAsync(methodologyId, ct).ConfigureAwait(false)
            : new MethodologySymbols([], [], []);

        // ✎ hse400-direct-ref P1 (AC-5): вибір у редакторі для DOCVALUE — шаблон-джерело → таблиця поточної версії → рядок.
        IReadOnlyList<ExpressionSourceTemplateDto> sources = sourceDocuments is not null
            ? [.. (await sourceDocuments.ListSourceTemplatesAsync(ct).ConfigureAwait(false))
                .Select(t => new ExpressionSourceTemplateDto(
                    t.Code, [.. t.Tables.Select(table => new ExpressionSourceTableDto(table.Code, table.Rows))]))]
            : [];

        return new ExpressionMetadataDto(
            functions,
            [.. symbols.Constants.Select(s => Symbol(s, unitById))],
            [.. symbols.Formulas.Select(s => Symbol(s, unitById))],
            [.. symbols.Arguments.Select(s => Symbol(s, unitById))],
            headers,
            sources);
    }

    /// <summary>Поля шапки документа — <c>HDR.</c> (<c>02b</c> §3.3 п. 4).</summary>
    /// <remarks>
    /// ⛔ Джерело — <see cref="HeaderFieldDef"/> версії, тобто РІВНО те, проти
    /// чого резолвить посилання публікація (<c>ReferenceResolver.ResolveHeader</c>
    /// над <c>snapshot.HeaderFields</c>) і що читає рушій у рантаймі
    /// (<c>HeaderValueMapping</c>). До 2026-09-24 тут стояли колонки з
    /// <c>IsBusinessKey</c>/<c>IsScopeField</c> — формулювання <c>02b</c> з часів,
    /// коли окремих полів шапки ще не було. Наслідок: на версії з трьома полями
    /// шапки <c>HDR.</c> не підказував нічого, а на версії з діловим ключем —
    /// підказував ім'я, на яке публікація відповідала «Поля шапки … немає».
    ///
    /// ⚠ <c>Note</c> — тип даних поля: одиниці поле шапки не має, а назва
    /// локалізована і мовою користувача тут не вибирається.
    /// </remarks>
    private async Task<IReadOnlyList<ExpressionSymbolDto>> HeadersAsync(
        int templateVersionId, CancellationToken ct)
    {
        await Security.PermissionCheck
            .RequireAsync(access, currentUser, "Template.View", ct)
            .ConfigureAwait(false);

        // ⛔ `GetWithStructureAsync`, а не `IRepository.GetAsync`: другий вантажить
        // версію БЕЗ навігацій, і знімок виходив порожнім.
        var version = await versions.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);

        return
        [
            .. PublishChecks.Snapshot(version).HeaderFields
                .Where(f => !f.IsDeleted)
                .OrderBy(f => f.Ordinal)
                .ThenBy(f => f.Code, StringComparer.Ordinal)
                .Take(MaxHeaders)
                .Select(f => new ExpressionSymbolDto(f.Code, null, f.DataType.ToString())),
        ];
    }

    /// <summary>
    /// Склад функцій діалекту.
    /// </summary>
    /// <param name="dialect">Діалект виразу.</param>
    /// <param name="mode">
    /// Числовий режим версії методології; <c>null</c> — версії не передали.
    /// </param>
    /// <remarks>
    /// ⛔ Два діалекти — два каталоги, і питати не той означає підказувати не
    /// ту мову. До кроку <c>I.14</c> обидва бралися з
    /// <see cref="FunctionRegistry"/>, і редактор пропонував методологу
    /// <c>POWER</c>, <c>SWITCH</c> і <c>SUM</c> — імена, яких чинний рушій не
    /// знає, а діапазонів у діалекті B немає за побудовою (<c>Q-082</c>).
    ///
    /// ⚠ Без версії (<paramref name="mode"/> — <c>null</c>) віддається ВЕСЬ
    /// каталог із позначкою ярусу. Приховати <c>Extension</c> «про всяк
    /// випадок» означало б сховати їх і від версії в <c>Strict</c>, де вони
    /// законні.
    /// </remarks>
    private static List<ExpressionFunctionDto> Functions(
        ExpressionDialect dialect, NumericMode? mode)
    {
        if (dialect == ExpressionDialect.Template)
        {
            var registry = new FunctionRegistry();

            return
            [
                .. FunctionRegistry.Names
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .Select(name => Function(name, registry.GetSignature(name), FunctionTier.Core)),
            ];
        }

        return
        [
            .. DialectCatalog.Names
                .Where(name => mode is not { } numeric || DialectCatalog.IsAllowedIn(name, numeric))
                .OrderBy(name => name, StringComparer.Ordinal)
                .Select(name => Function(
                    name, DialectCatalog.Find(name), DialectCatalog.TierOf(name))),
        ];
    }

    /// <summary>Числовий режим версії методології.</summary>
    /// <remarks>
    /// ⚠ Права тут не додаються: перелік функцій — це склад МОВИ, а не дані
    /// версії, і <c>Calculation.View</c> на нього вже перевірено. Читається
    /// рівно одне поле, і воно не є ані числом, ані формулою.
    /// </remarks>
    private async Task<NumericMode?> NumericModeAsync(int methodologyVersionId, CancellationToken ct)
    {
        var methodology = await methodologies
            .FindByVersionAsync(methodologyVersionId, ct)
            .ConfigureAwait(false);

        return methodology?.Versions.FirstOrDefault(v => v.Id == methodologyVersionId)?.NumericMode;
    }

    private static ExpressionFunctionDto Function(
        string name, FunctionSignature? signature, FunctionTier tier)
        => new(
            name,
            signature?.MinArgs ?? 0,
            signature?.MaxArgs,
            signature?.AcceptsRange ?? false,
            signature?.ResultType.ToString(),
            tier.ToString());

    private static ExpressionSymbolDto Symbol(
        MethodologySymbol symbol, Dictionary<int, string> unitById)
        => new(
            symbol.Name,
            symbol.UnitId is { } id && unitById.TryGetValue(id, out var code) ? code : null,
            symbol.Note);

    /// <summary>Стеля полів шапки — межа запиту, не захист.</summary>
    private const int MaxHeaders = 1_000;
}

/// <summary>Склад мови виразів для діалекту й контексту.</summary>
/// <param name="Functions">Функції діалекту з сигнатурами.</param>
/// <param name="Constants">Константи методології — префікс <c>CST.</c>.</param>
/// <param name="Formulas">Формули тієї самої версії — префікс <c>!</c>.</param>
/// <param name="Arguments">Поля рядка джерела — префікс <c>@</c>.</param>
/// <param name="Headers">Поля шапки документа — префікс <c>HDR.</c>.</param>
/// <param name="Sources">
/// ✎ hse400-direct-ref P1 (AC-5): шаблони-джерела <c>DOCVALUE</c> (один документ на проєкт) з таблицями й рядками
/// поточної версії — вибір у редакторі; порожньо — джерел немає.
/// </param>
public sealed record ExpressionMetadataDto(
    IReadOnlyList<ExpressionFunctionDto> Functions,
    IReadOnlyList<ExpressionSymbolDto> Constants,
    IReadOnlyList<ExpressionSymbolDto> Formulas,
    IReadOnlyList<ExpressionSymbolDto> Arguments,
    IReadOnlyList<ExpressionSymbolDto> Headers,
    IReadOnlyList<ExpressionSourceTemplateDto> Sources);

/// <summary>✎ hse400-direct-ref P1: шаблон-джерело <c>DOCVALUE</c>.</summary>
/// <param name="Code">Код шаблону (перший аргумент).</param>
/// <param name="Tables">Таблиці поточної версії (другий аргумент) з рядками (третій).</param>
public sealed record ExpressionSourceTemplateDto(string Code, IReadOnlyList<ExpressionSourceTableDto> Tables);

/// <summary>✎ hse400-direct-ref P1: таблиця шаблону-джерела.</summary>
/// <param name="Code">Код таблиці.</param>
/// <param name="Rows">Рядки (показники), які читає <c>DOCVALUE</c>.</param>
public sealed record ExpressionSourceTableDto(string Code, IReadOnlyList<string> Rows);

/// <summary>Функція діалекту та її сигнатура.</summary>
/// <param name="Name">Ім'я.</param>
/// <param name="MinArgs">Мінімум аргументів.</param>
/// <param name="MaxArgs">Максимум; <c>null</c> — необмежено (агрегати).</param>
/// <param name="AcceptsRange">Чи приймає діапазон рядків замість скалярів.</param>
/// <param name="ResultType">Тип результату; <c>null</c> — сигнатури немає.</param>
/// <param name="Tier">
/// Ярус: <c>Core</c> — чинний рушій це вміє; <c>Extension</c> — ні.
/// </param>
/// <remarks>
/// ⛔ Ярус віддає СЕРВЕР, а не виводить клієнт із зашитого переліку. Інакше
/// «поза набором чинної системи» стало б другою правдою про мову: замір
/// (<c>tests/Ecr.Legacy.Probe</c>) переніс би <c>Ln</c> в ядро, а редактор
/// далі позначав би її як розширення.
/// </remarks>
public sealed record ExpressionFunctionDto(
    string Name,
    int MinArgs,
    int? MaxArgs,
    bool AcceptsRange,
    string? ResultType,
    string Tier);

/// <summary>Символ, на який може посилатися вираз.</summary>
/// <param name="Name">Ім'я без префікса.</param>
/// <param name="Unit">Позначення одиниці; <c>null</c> — безрозмірний.</param>
/// <param name="Note">Коротке пояснення: категорія, тип даних.</param>
public sealed record ExpressionSymbolDto(string Name, string? Unit, string? Note);
