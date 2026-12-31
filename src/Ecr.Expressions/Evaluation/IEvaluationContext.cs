using Ecr.Expressions.Ast;

namespace Ecr.Expressions.Evaluation;

/// <summary>Джерело даних для обчислення.</summary>
/// <remarks>
/// ⚠ Обчислювач читає посилання ЛИШЕ через <see cref="Read"/>, якому віддає
/// вузол AST цілком. Причина: у дереві посилання записане КОДАМИ
/// (<c>[Water_07].[Main].[7001001].[Jan]</c>), а сховище адресується
/// ідентифікаторами, і резолвінг кодів потребує знімка метаданих, якого в
/// обчислювача немає й не має бути. Решта членів — нижчий рівень, на якому
/// реалізація <see cref="Read"/> і будується.
/// </remarks>
public interface IEvaluationContext
{
    /// <summary>
    /// Значення посилання: одна комірка, діапазон або предикат.
    /// </summary>
    /// <remarks>
    /// Порожній список — це не помилка, а порожня множина: агрегат над нею
    /// має визначений результат (02b §6.1). Нерезолвлене в рантаймі посилання
    /// повертається як єдиний елемент <c>#REF</c>, а вихід за межі проєкту за
    /// <c>PeriodOffset</c> — як <c>null</c>: січень не має попереднього
    /// місяця, і це нормальна ситуація, а не збій (02b §3.2).
    /// </remarks>
    /// <param name="reference">Вузол посилання з дерева виразу.</param>
    public IReadOnlyList<ExpressionValue> Read(CellReferenceNode reference);

    /// <summary>Значення комірки; відсутня комірка → <c>DefaultValue</c> або <c>null</c> (02b §6.3).</summary>
    public ExpressionValue GetCell(int tableDefId, string rowKey, int columnDefId, int periodOffset);

    /// <summary>Значення рядків за предикатом — для динамічних діапазонів.</summary>
    public IReadOnlyList<ExpressionValue> GetCellsByPredicate(int tableDefId, string filterJson, int columnDefId);

    /// <summary>Аргумент методології (<c>@Name</c>).</summary>
    public ExpressionValue GetArgument(string name);

    /// <summary>Константа методології (<c>CST.Name</c>), резолвлена за категорією і датою.</summary>
    public ExpressionValue GetConstant(string name);

    /// <summary>Результат іншої формули цієї версії (<c>!Name</c>).</summary>
    public ExpressionValue GetFormulaResult(string name);

    /// <summary>Поле шапки документа (<c>HDR.Name</c>).</summary>
    public ExpressionValue GetHeader(string name);

    /// <summary>
    /// Значення поля запису довідника (<c>REGFIELD(lookup, 'код')</c>);
    /// <paramref name="registryEntryId"/> — id запису, узятий зі значення
    /// Lookup-комірки тим самим шляхом, яким комірки взагалі читаються у
    /// формулах (звичайний аргумент функції), а не новим механізмом.
    /// </summary>
    /// <param name="registryEntryId">Запис довідника.</param>
    /// <param name="fieldCode">Код поля (<c>RegistryFieldDef.Code</c>).</param>
    /// <returns>
    /// Типізоване значення поля; запису чи поля немає — <c>#REF</c> (той самий
    /// код, яким рушій вже позначає нерезолвлене посилання).
    /// </returns>
    /// <remarks>
    /// ⚠ Замовчування — <c>#REF</c>, а не виняток чи <c>NotImplementedException</c>
    /// (той самий принцип, що <c>ITypeContext.GetConstantType</c> у <c>Binding</c>).
    /// Діалекти й контексти, які документа не бачать за побудовою (методологія,
    /// діалект звітів), успадковують цю відмову без окремого перевизначення —
    /// так само, як вони вже відмовляють у <see cref="GetCell"/> і
    /// <see cref="GetHeader"/>. Контексти, де реєстр справді доступний
    /// (шаблон, правила валідації), перевизначають метод реальними даними.
    /// </remarks>
    public ExpressionValue GetRegistryField(long registryEntryId, string fieldCode)
        => ExpressionValue.Error(ExpressionErrors.BadReference);

    /// <summary>
    /// Знімок довідників прогону для функцій <c>REG*</c> і полів <c>ROW.</c>
    /// (FEATURE-REGISTRY-TABLES §5.7); <c>null</c> — знімка немає.
    /// </summary>
    /// <remarks>
    /// ⚠ Замовчування — <c>null</c>, і з тієї самої причини, що в
    /// <see cref="GetRegistryField"/>: член інтерфейсу за замовчуванням не ламає
    /// жодної наявної реалізації, а контексти, що довідників не бачать (діалект
    /// звітів, методологія до RT-23a), успадковують відмову без перевизначення.
    /// Без знімка функції довідників дають <c>#REF</c>, а не виняток: одна
    /// формула не сміє зірвати прогін.
    ///
    /// ⛔ Властивість, а не метод «завантаж»: знімок вантажиться ДО обчислення
    /// (<c>GenericCalculationModule.PrepareAsync</c>, <c>RecalculationService</c>),
    /// а контекст лише віддає вже готовий.
    /// </remarks>
    public IRegistrySnapshot? Registries => null;

    /// <summary>What a named value was given once and for all, as it is written; <c>null</c> - not known, or it was given more than once.</summary>
    /// <param name="name">Name.</param>
    public Ast.AstNode? StandsFor(string name) => null;

    /// <summary>
    /// Код речовини ПОТОЧНОГО проходу методології (<c>CURRENT_SUBSTANCE()</c>);
    /// <c>null</c> — прохід без речовини (формула рівня рядка, версія без складу речовин)
    /// або контекст, що речовин не має.
    /// </summary>
    /// <remarks>
    /// ⚠ Замовчування — <c>null</c>, як у <see cref="Registries"/>: контексти, що речовин не
    /// знають (шаблон, звіти), символ не бачать, і функція дає <c>#REF</c>, а не виняток.
    /// </remarks>
    public string? CurrentSubstanceCode => null;

    /// <summary>
    /// Показувана назва аркуша, у якому обчислюється формула (<c>SHEETNAME()</c>, діалект шаблону): для копії аркуша —
    /// «&lt;Назва&gt; N»; <c>null</c> — контекст аркуша не має (правило валідації, перевірка виразу, звіт).
    /// </summary>
    /// <remarks>
    /// ⚠ Замовчування — <c>null</c>, як у <see cref="CurrentSubstanceCode"/>: контексти без аркуша функцію бачать як
    /// порожнє значення (<c>null</c>, 02b §7), а не виняток. Контекст перерахунку документа
    /// (<c>SliceEvaluationContext</c>) дає назву екземпляра аркуша, а без даних документа — назву аркуша шаблону.
    /// </remarks>
    public string? SheetName => null;

    /// <summary>
    /// ✎ hse400-direct-ref P1: значення документів-джерел ПРОЄКТУ документа прогону для <c>DOCVALUE</c>
    /// (<see cref="SourceDocumentForms"/>); <c>null</c> — прогін без документа (тест-кейс, симуляція): «немає проєкту».
    /// </summary>
    /// <remarks>⚠ Замовчування — <c>null</c>, як у <see cref="Registries"/>: контекст без документа джерела не бачить.</remarks>
    public ISourceDocumentLookup? SourceDocuments => null;

    /// <summary>
    /// ✎ calc-pi-2b: довідкові потоки розрахунку, підготовлені до обчислення, для <c>STREAMVALUE</c>
    /// (<see cref="ReferenceStreamForms"/>); <c>null</c> — потоків не готували (перегляд, тест без сховища): <c>null</c>.
    /// </summary>
    public IReferenceStreamLookup? ReferenceStreams => null;

    /// <summary>
    /// ✎ hse400-direct-ref P1 (AC-6): місяць колонки, у якій рахується формула (<c>ColumnDef.MonthNumber</c> місячної
    /// колонки); <c>null</c> — не місячна колонка або контекст колонок не має: тоді <c>DOCVALUE</c> бере місяць періоду.
    /// </summary>
    public int? SourceMonth => null;

    /// <summary>Календарний контекст. Значення залежать від <c>CalendarMode</c> (D-78).</summary>
    public PeriodContext Period { get; }

    /// <summary>Конверсія одиниць для функції <c>CONVERT</c>.</summary>
    public ExpressionValue Convert(ExpressionValue value, string fromUnitCode, string toUnitCode);
}
