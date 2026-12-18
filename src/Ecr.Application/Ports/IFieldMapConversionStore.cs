// src/Ecr.Application/Ports/IFieldMapConversionStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-603 крок 10: сховище переведення мапінгів поля на одну комірку (<c>ext.EntityFieldMap</c> з адресатом-рядком —
/// «legacy») на прив'язки комірок до PI (<c>ext.CellSourceBinding</c>).
/// </summary>
/// <remarks>
/// ⚠ Окремий порт, а не нові методи <see cref="ICellSourceBindingStore"/>: перевод — разова дія адміністратора над
/// багатьма мапінгами, і його запити (кандидати з усіма ознаками відмов одним запитом, комірки людини по всіх
/// документах таблиці) не мають обтяжувати сховище, яке читають зріз і синк.
/// </remarks>
public interface IFieldMapConversionStore
{
    /// <summary>Найбільше мапінгів, що їх перевод бере за один запит (захист від «усі мапінги установки»).</summary>
    public const int MaxCandidates = 2000;

    /// <summary>Чи є версія шаблону (будь-якого стану).</summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> TemplateVersionExistsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Мапінги поля на колонку з адресатом-рядком (<c>TargetRowKey</c> задано) у межах <paramref name="scope"/> з
    /// колонкою, таблицею й ознаками відмов — ОДИН запит, не більше <see cref="MaxCandidates"/> + 1 рядків (зайвий рядок
    /// каже викликачу, що межу перевищено). Порядок — таблиця, колонка, рядок, мапінг.
    /// </summary>
    /// <param name="scope">Сутність джерела, таблиця або версія шаблону (рівно одне).</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<FieldMapConversionCandidate>> FindCandidatesAsync(FieldMapConversionScope scope, CancellationToken ct);

    /// <summary>
    /// Таблиці з переліку, чиї екземпляри періодів «до X» лежать на таблиці ІНШОЇ версії (B2, перенос «з місяця»), і хоч
    /// один такий період не закритий: мапінг пише туди через відповідність таблиць, а прив'язка живе на таблиці своєї
    /// версії й туди не писала б.
    /// </summary>
    /// <param name="tableDefIds">Таблиці мапінгів.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlySet<int>> VersionSplitTablesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Скільки комірок кожної цілі зараз несуть значення людини: непорожнє введене значення, остання зміна в журналі —
    /// людська (<c>CellChangeOrigins.HumanOriginsSql</c>, те саме правило, яким legacy-синк їх не перезаписує), позначки
    /// ручного значення ще немає. Усі оригінальні екземпляри таблиці, усі періоди; одна команда.
    /// </summary>
    /// <param name="cells">Цілі (таблиця, колонка, рядок).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>(колонка, рядок) → кількість; цілі без таких комірок у словнику немає.</returns>
    public Task<IReadOnlyDictionary<(int ColumnDefId, string RowKey), int>> CountHumanCellsAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, CancellationToken ct);

    /// <summary>
    /// Ставить позначку «ручне значення замість PI» (<c>doc.CellFormulaOverride</c>, <c>SourceKind = Pi</c>) на кожну
    /// комірку, яку рахує <see cref="CountHumanCellsAsync"/>, — значення комірки не змінюється. Одна команда, у
    /// транзакції викликача.
    /// </summary>
    /// <param name="cells">Цілі з прив'язкою, що їх тепер наповнює.</param>
    /// <param name="reason">Системна причина позначки.</param>
    /// <param name="userId">Хто переводить.</param>
    /// <param name="at">Коли (UTC, з <c>IClock</c>).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Прив'язка → скільки позначок поставлено.</returns>
    public Task<IReadOnlyDictionary<int, int>> KeepHumanCellsAsManualAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, string reason, int userId, DateTime at, CancellationToken ct);
}

/// <summary>Межі переводу: рівно одне з трьох.</summary>
/// <param name="SourceEntityId">Усі мапінги сутності джерела.</param>
/// <param name="TableDefId">Усі мапінги на колонки таблиці шаблону.</param>
/// <param name="TemplateVersionId">Усі мапінги на колонки таблиць версії шаблону.</param>
public sealed record FieldMapConversionScope(int? SourceEntityId, int? TableDefId, int? TemplateVersionId);

/// <summary>Мапінг-кандидат з усім, що потрібно для рішення, одним рядком.</summary>
/// <param name="Map">Мапінг (без відстеження).</param>
/// <param name="Column">Колонка-ціль (може бути видалена).</param>
/// <param name="Table">Таблиця колонки (може бути видалена).</param>
/// <param name="SheetDeleted">Аркуш таблиці видалено.</param>
/// <param name="TemplateVersionId">Версія шаблону таблиці.</param>
/// <param name="SharedCount">Скільки мапінгів (будь-якого стану й сутності) адресують ту саму комірку, разом із цим.</param>
/// <param name="CellTaken">Комірку вже займає чинна прив'язка.</param>
/// <param name="TemplateRowExists">У шаблоні таблиці є живий <c>RowDef</c> з цим ключем.</param>
public sealed record FieldMapConversionCandidate(
    EntityFieldMap Map,
    ColumnDef Column,
    TableDef Table,
    bool SheetDeleted,
    int TemplateVersionId,
    int SharedCount,
    bool CellTaken,
    bool TemplateRowExists);

/// <summary>Комірка шаблону (таблиця, колонка, рядок) і прив'язка, що її наповнює (у пробному запуску — <c>0</c>).</summary>
/// <param name="BindingId">Прив'язка.</param>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="RowKey">Ключ рядка.</param>
public sealed record ConvertedCellTarget(int BindingId, int TableDefId, int ColumnDefId, string RowKey);
