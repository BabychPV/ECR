// src/Ecr.Application/Ports/ISourceIssueReader.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// B80 (N4, R3.2): місяць документа-споживача, чий місяць документа-джерела не затверджено (споживач ще не затверджений)
/// або змінився після затвердження споживача.
/// </summary>
/// <param name="Kind"><see cref="ISourceIssueReader.SourceMonthNotApproved"/> чи <see cref="ISourceIssueReader.SourceChangedAfterApproval"/>.</param>
/// <param name="PeriodKey">Період документа-споживача, якого стосується рядок.</param>
/// <param name="MonthNumber">Місяць (1–12), яким період споживача володіє і який читає з джерела.</param>
/// <param name="SourcePeriodKey">Місяць джерела <c>yyyyMM</c>.</param>
/// <param name="SourceDocumentId">Документ-джерело, який обрав би завантажувач за рік (найбільший id).</param>
/// <param name="SourceProjectCode">Код проєкту документа-джерела.</param>
/// <param name="SourceDocumentKey">Бізнес-ключ документа-джерела.</param>
/// <param name="SourceApprovedAt">Коли затверджено місяць джерела (UTC); <c>null</c> — зараз не затверджено.</param>
/// <param name="ApprovedAt">Коли затверджено місяць споживача (UTC); <c>null</c> — споживач не затверджений.</param>
/// <param name="SourceChangedAt">
/// ✎ F5-R (D-570): зв'язка в стані <c>Any</c> — коли востаннє змінено дані місяця джерела після затвердження споживача
/// (UTC); тоді <paramref name="Kind"/> = <see cref="ISourceIssueReader.SourceChangedAfterApproval"/>, а
/// <paramref name="SourceApprovedAt"/> = <c>null</c> (за <c>Any</c> затвердження джерела не вимагається). Для
/// <c>ApprovedOnly</c> — <c>null</c>.
/// </param>
public sealed record SourceIssueRow(
    string Kind,
    int PeriodKey,
    int MonthNumber,
    int SourcePeriodKey,
    long SourceDocumentId,
    string SourceProjectCode,
    string SourceDocumentKey,
    DateTime? SourceApprovedAt,
    DateTime? ApprovedAt,
    DateTime? SourceChangedAt = null)
{
    /// <summary>
    /// The numbers of the source are not those an approved sheet was calculated from (a link in the state <c>Any</c>);
    /// <see cref="SourceChangedAt"/> may be unknown. Such a row says nothing about the approval of the source and blocks nothing.
    /// </summary>
    public bool DataChanged { get; init; }

    /// <summary>What the periods of the project of the source are; <c>null</c> - not known (the source is gone).</summary>
    public PeriodKind? SourcePeriodKind { get; init; }

    /// <summary>The period of the source that has the month: 202602 for April in a project of quarters.</summary>
    public int SourceOwnerPeriodKey => SourcePeriods.OwnerOf(SourcePeriodKind, SourcePeriodKey);

    /// <summary>
    /// The approved sheets of the consumer that hold the older numbers, when the month as a whole is not approved or its sheets were
    /// calculated apart; <c>null</c> - the row is about the whole month. The caller names only sheets the reader may see.
    /// </summary>
    public IReadOnlyList<SourceIssueSheet>? ApprovedSheets { get; init; }

    /// <summary>
    /// The rows this one was joined from, one for each source with its own sheets and moments; <c>null</c> - there is one source. The
    /// panel shows these, so that no source hides another one.
    /// </summary>
    public IReadOnlyList<SourceIssueRow>? PerSource { get; init; }

    /// <summary>
    /// Rows of one kind about one month, as one row of the panel: the source of the first, the sheets of all (<c>null</c> - one of them is
    /// about the month as a whole) and the earliest of their approvals.
    /// </summary>
    /// <param name="rows">At least one row, each about one source.</param>
    public static SourceIssueRow Join(IReadOnlyList<SourceIssueRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return rows.Count == 1
            ? rows[0]
            : rows[0] with
            {
                ApprovedAt = rows.Min(r => r.ApprovedAt),
                ApprovedSheets = rows.Any(r => r.ApprovedSheets is null)
                    ? null
                    : [.. rows.SelectMany(r => r.ApprovedSheets!).DistinctBy(s => (s.SheetDefId, s.SheetCopyId))],
                PerSource = rows,
            };
    }
}

/// <summary>An approved sheet whose source changed since.</summary>
/// <param name="SheetDefId">Sheet (visibility).</param>
/// <param name="NameL10n">Its name in the document; with its number when the sheet has copies.</param>
/// <param name="SheetCopyId">The copy; <c>null</c> - the original.</param>
public sealed record SourceIssueSheet(int SheetDefId, Ecr.Domain.ValueObjects.LocalizedText NameL10n, long? SheetCopyId = null);

/// <summary>A period of a document whose source changed after an approval, for the document list.</summary>
/// <param name="PeriodKey">Period of the document.</param>
/// <param name="ApprovedSheetIds">The approved sheets it is about; <c>null</c> - the month as a whole.</param>
public sealed record SourceChangedPeriod(int PeriodKey, IReadOnlyList<int>? ApprovedSheetIds);

/// <summary>✎ land-gas-silent-zero: місяць документа-споживача, порахований на місяці джерела без складу.</summary>
/// <param name="PeriodKey">Період документа-споживача.</param>
/// <param name="MonthNumber">Місяць (1-12), який період читає з джерела.</param>
/// <param name="SourcePeriodKey">Місяць джерела <c>yyyyMM</c>.</param>
/// <param name="SourceDocumentId">Документ-джерело.</param>
/// <param name="SourceProjectCode">Код проєкту джерела.</param>
/// <param name="SourceDocumentKey">Бізнес-ключ джерела.</param>
/// <param name="Rows">Зачеплені рядки споживача (непорожньо).</param>
/// <param name="Kind">✎ no-hardcode PR5: <see cref="ISourceIssueReader.SourceMonthEmpty"/> чи <see cref="ISourceIssueReader.SourceStreamAmbiguous"/>.</param>
public sealed record SourceEmptyMonthRow(
    int PeriodKey,
    int MonthNumber,
    int SourcePeriodKey,
    long SourceDocumentId,
    string SourceProjectCode,
    string SourceDocumentKey,
    IReadOnlyList<SourceEmptyMonthConsumerRow> Rows,
    string Kind = ISourceIssueReader.SourceMonthEmpty)
{
    /// <inheritdoc cref="SourceIssueRow.SourcePeriodKind" />
    public PeriodKind? SourcePeriodKind { get; init; }

    /// <inheritdoc cref="SourceIssueRow.SourceOwnerPeriodKey" />
    public int SourceOwnerPeriodKey => SourcePeriods.OwnerOf(SourcePeriodKind, SourcePeriodKey);
}

/// <summary>The period of a project that has a month.</summary>
public static class SourcePeriods
{
    /// <summary>The same rule as the way back, from a period to its months.</summary>
    /// <param name="kind">Kind of the periods; <c>null</c> - not known: the month itself.</param>
    /// <param name="monthKey">Month, <c>yyyyMM</c>.</param>
    public static int OwnerOf(PeriodKind? kind, int monthKey)
    {
        var (year, month) = (monthKey / 100, monthKey % 100);
        return (year * 100) + kind switch
        {
            PeriodKind.Yearly => 1,
            PeriodKind.Quarterly => ((month - 1) / 3) + 1,
            _ => month,
        };
    }
}

/// <summary>✎ land-gas-silent-zero: рядок споживача, порахований на порожньому складі.</summary>
/// <param name="TableDefId">Таблиця (видимість).</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="SheetCopyId">Копія аркуша; <c>null</c> - оригінал.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="Streams">Порожні потоки джерела, які читає рядок.</param>
public sealed record SourceEmptyMonthConsumerRow(
    int TableDefId, string TableCode, long? SheetCopyId, string RowKey, IReadOnlyList<string> Streams);

/// <summary>
/// B80 (N4, R3.2): проблеми «джерела» документа-споживача зв'язки в стані <c>ApprovedOnly</c> для панелі проблем
/// розрахунку — за тими самими правилами, що й ворота подання (<see cref="ISourceMonthApprovalGate"/>).
/// </summary>
/// <remarks>
/// ⛔ За вимкненого читання з документа, без споживача, без документа-джерела за рік (A5) — порожньо. ✎ F5-R (D-570): за
/// <c>Any</c> — лише рядки <see cref="SourceChangedAfterApproval"/> ЗАТВЕРДЖЕНИХ періодів (дані джерела змінено після
/// затвердження); жоден період не затверджено — запит зв'язок і станів, і нічого більше.
/// Видимість документа-джерела вирішує викликач (сховище доступу не знає).
/// </remarks>
public interface ISourceIssueReader
{
    /// <summary>Місяць споживача не затверджено, а місяць джерела не затверджено (те саме правило, що й ворота N2b).</summary>
    public const string SourceMonthNotApproved = "SourceMonthNotApproved";

    /// <summary>
    /// Місяць споживача затверджено, але місяць джерела зараз не затверджено або затверджено ПІЗНІШЕ за споживача
    /// (консервативно: і тоді, коли числа повторного затвердження ті самі, R3.2). ✎ F5-R (D-570): за <c>Any</c> — дані
    /// місяця джерела змінено після затвердження споживача (<see cref="SourceIssueRow.SourceChangedAt"/>).
    /// </summary>
    public const string SourceChangedAfterApproval = "SourceChangedAfterApproval";

    /// <summary>
    /// The consumer month is a draft and its numbers were calculated from source data that has changed since; no recalculation is
    /// queued. Recalculating the document clears it, and submission is refused until then.
    /// </summary>
    public const string SourceChangedAfterCalculation = "SourceChangedAfterCalculation";

    /// <summary>
    /// The same in a month that is closed and whose project window has ended: a recalculation would be refused there, so the way out
    /// is another one (extend the window or reopen the month). It never blocks anything.
    /// </summary>
    public const string SourceChangedInClosedMonth = "SourceChangedInClosedMonth";

    /// <summary>
    /// ✎ hse400-direct-ref P1 (P-1130-HSE400-NOSRC, AC-4; людина 30.11: «Немає даних» з причиною): формули документа
    /// читають <c>DOCVALUE</c>, а в ПРОЄКТІ документа за рік немає документа шаблону-джерела (HSE400). Даних немає, подання
    /// й затвердження заблоковано; <see cref="SourceIssueRow.SourceDocumentId"/> = 0, код проєкту — проєкту споживача.
    /// </summary>
    public const string SourceProjectMissing = "SourceProjectMissing";

    /// <summary>
    /// ✎ land-gas-silent-zero (R3): місяць джерела введено самими нулями (складу газу немає), а документ-споживач має на ньому
    /// результати. Значень не змінює й подання не блокує; окремо від <see cref="ListSourceIssuesAsync"/>, щоб ворота подання
    /// (<c>SubmissionSourceGate</c>) і каскад цього виду не бачили.
    /// </summary>
    public const string SourceMonthEmpty = "SourceMonthEmpty";

    /// <summary>
    /// ✎ no-hardcode PR5 (координатор 15.12): місяць джерела без складу, а рядок споживача читає таблицю джерела умовою, з
    /// якої потік за текстом рядка однозначно не виводиться (<c>Ecr.Expressions.Binding.SourceTableMappings</c>): названо
    /// рядок і всі порожні потоки місяця замість здогаду. Як і <see cref="SourceMonthEmpty"/>, подання не блокує.
    /// </summary>
    public const string SourceStreamAmbiguous = "SourceStreamAmbiguous";

    /// <summary>
    /// What a check saves for the document list about the source document: how many months of <see cref="ListEmptyMonthsAsync"/>, and
    /// on which state of the source and of the results they were counted.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> — the document reads no source document.</returns>
    public Task<Documents.Issues.CheckSourceNote?> CheckNoteAsync(long documentId, int periodKey, CancellationToken ct)
        => Task.FromResult<Documents.Issues.CheckSourceNote?>(null);

    /// <summary>✎ land-gas-silent-zero: місяці джерела без складу з рядками споживача (<see cref="SourceMonthEmpty"/>).</summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKeys">Періоди документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>За зростанням періоду й місяця; видимість рядків і джерела вирішує викликач.</returns>
    public Task<IReadOnlyList<SourceEmptyMonthRow>> ListEmptyMonthsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SourceEmptyMonthRow>>([]);

    /// <summary>
    /// Months not approved yet whose numbers come from older source data, without those a queued job will calculate again
    /// (<see cref="SourceChangedAfterCalculation"/>). Apart from <see cref="ListSourceIssuesAsync"/>: the targets of submission ask
    /// that one often and do not need this.
    /// </summary>
    /// <param name="documentId">Consumer document.</param>
    /// <param name="periodKeys">Periods of the document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<SourceIssueRow>> ListOutdatedMonthsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SourceIssueRow>>([]);

    /// <summary>Проблеми джерела для документа за періоди.</summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKeys">Періоди документа (один — звичайне читання; місяці року — річна розкладка).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Рядки за зростанням періоду й місяця; порожньо — проблем немає або правило не діє.</returns>
    public Task<IReadOnlyList<SourceIssueRow>> ListSourceIssuesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// ✎ F5-R (D-570): затверджені періоди документів (перелік документів), чиє джерело змінилося після затвердження —
    /// рядки <see cref="SourceChangedAfterApproval"/> будь-якого стану зв'язки, ті самі, що в
    /// <see cref="ListSourceIssuesAsync"/>.
    /// </summary>
    /// <param name="approved">Document - its periods where at least one sheet may be approved (the others need not be asked about).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Документ → такі періоди за зростанням; документа без них у словнику немає.</returns>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<SourceChangedPeriod>>> ListSourceChangedPeriodsAsync(
        IReadOnlyDictionary<long, IReadOnlyList<int>> approved, CancellationToken ct);
}
