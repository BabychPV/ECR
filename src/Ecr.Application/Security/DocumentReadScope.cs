using System.Runtime.CompilerServices;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>
/// Що з документа профіль БАЧИТЬ нижче рівня проєкту: таблиці й колонки (S6).
/// </summary>
/// <remarks>
/// ⛔ S6 (enterprise-аудит безпеки, 2026-09-28). До цього читання знало лише
/// рівень проєкту, тож <c>IsDeny</c> на аркуш, таблицю чи колонку сірив
/// редагування, а значення все одно віддавались — зрізом таблиці й
/// порівнянням версій. ФВ-6.6: «<c>IsDeny</c> виграє завжди, на будь-якому рівні».
///
/// ⚠ Рішення по кожному ресурсу приймає <see cref="EditRules.CanRead"/> — те
/// саме правило, що й для запису, з порогом <c>Read</c>. Тут лише обхід
/// структури шаблону й пам'ять уже прийнятих рішень: зріз питає про кожну
/// комірку, а колонок у таблиці десятки.
///
/// ⚠ Невідома знімку колонка чи таблиця — НЕ видима (закрито за замовчуванням):
/// значення, якому структура не знає місця, показувати нема куди і нема чому.
///
/// ⚠ Рішення про проєкт тут не повторюється як окремий крок: <see cref="EditRules.CanRead"/>
/// і так перевіряє заборону й грант проєкту, а викликачі до того вже
/// відмовили невидимому документу (<c>DocumentVisibility</c>).
///
/// A project may stand on several versions of its template, and each has limits of its own. ⛔ One rule for every reader (<see cref="ThereToo"/>): in the limits of
/// a month a part is readable when it is so itself AND what it is in the version of that month is so. A part that version does not have is readable only for who
/// has nothing closed in the month. So <see cref="InPeriod"/> is all that a reader has to say; nobody maps ids by himself.
/// </remarks>
public sealed class DocumentReadScope
{
    private readonly AccessProfile _profile;
    private readonly int _projectId;
    private readonly PeriodKey? _period;
    private readonly TemplateVersionSnapshot _snapshot;

    /// <summary>The template structure these bounds were built on (all versions of the project's periods, merged).</summary>
    public TemplateVersionSnapshot Snapshot => _snapshot;

    private readonly IReadOnlyList<ParticipationGrant> _grants;
    private readonly int? _ownerUserId;
    private readonly long? _documentId;
    private readonly Dictionary<int, byte> _monthOfColumn;
    // ⛔ P-6 (аудит 2026-11-10): сім структурних мап — СПІЛЬНІ між запитами й користувачами (кеш за знімком,
    // `Structure.For`). Їх можна лише ЧИТАТИ: запис сюди змінив би межі читання іншого користувача.
    private readonly Dictionary<int, string> _tableCodes;
    private readonly Dictionary<int, string> _sheetCodes;
    private readonly Dictionary<int, int> _sheetOfTable;
    private readonly Dictionary<int, List<int>> _tablesOfSheet;
    private readonly Dictionary<int, int> _tableOfColumn;
    private readonly Dictionary<int, List<int>> _columnsOfTable;
    private readonly Dictionary<(int TableDefId, string Code), int> _columnByCode;
    private readonly Dictionary<string, List<int>> _tablesByCode;
    private readonly Dictionary<(string Sheet, int VersionId), int> _sheetOfVersion;
    private readonly Dictionary<(string Sheet, string Table, int VersionId), int> _tableOfVersion;
    private readonly Dictionary<int, int> _versionOfTable;
    private readonly Dictionary<int, int> _versionOfSheet;
    private readonly Dictionary<int, string> _columnCodes;
    private readonly int[] _versions;

    /// <summary>The version of the template the project stands on in the month of these limits; <c>null</c> - no month, or the project has one version.</summary>
    private readonly int? _version;

    // Пам'ять рішень — власна в кожних меж: залежить від профілю, періоду й надань.
    private readonly Dictionary<int, bool> _tables = [];
    private readonly Dictionary<int, bool> _columns = [];
    private readonly Dictionary<int, bool> _sheets = [];
    private readonly Dictionary<(PartKind Kind, int Id), bool> _thereToo = [];

    private enum PartKind
    {
        Sheet,
        Table,
        Column,
    }

    private DocumentReadScope(
        AccessProfile profile, int projectId, TemplateVersionSnapshot snapshot, PeriodKey? period,
        IReadOnlyList<ParticipationGrant> grants, int? ownerUserId, long? documentId)
    {
        _profile = profile;
        _ownerUserId = ownerUserId;
        _documentId = documentId;
        _projectId = projectId;
        _period = period;
        _snapshot = snapshot;
        _grants = grants;

        // ⛔ P-6 (аудит 2026-11-10): структура залежить лише від знімка — береться з кешу за знімком, а не
        // будується на кожне створення меж (і на кожен `InPeriod`). Мапи лише читаються.
        var structure = Structure.For(snapshot);
        _tableCodes = structure.TableCodes;
        _sheetCodes = structure.SheetCodes;
        _sheetOfTable = structure.SheetOfTable;
        _tablesOfSheet = structure.TablesOfSheet;
        _tableOfColumn = structure.TableOfColumn;
        _columnsOfTable = structure.ColumnsOfTable;
        _columnByCode = structure.ColumnByCode;
        _tablesByCode = structure.TablesByCode;
        _sheetOfVersion = structure.SheetOfVersion;
        _tableOfVersion = structure.TableOfVersion;
        _versionOfTable = structure.VersionOfTable;
        _versionOfSheet = structure.VersionOfSheet;
        _columnCodes = structure.ColumnCodes;
        _versions = structure.Versions;
        _monthOfColumn = structure.MonthOfColumn;
        _version = VersionOf(period);
    }

    /// <summary>
    /// Структурні мапи знімка; кеш за посиланням на знімок з підписом (як <c>RecalculationPlanBuilder.SnapshotIndex</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ <c>MetadataCache</c> віддає той самий екземпляр знімка, доки ревізія не змінилась; нова ревізія — новий
    /// екземпляр, тож інвалідація не потрібна, а запис зникає разом зі знімком (<see cref="ConditionalWeakTable{TKey,TValue}"/>).
    /// Підпис — страховка від знімка, добудованого після першого виклику (так роблять тести).
    /// </remarks>
    private sealed class Structure
    {
        private static readonly ConditionalWeakTable<TemplateVersionSnapshot, Structure> Cache = new();

        public required long Signature { get; init; }

        public Dictionary<int, string> TableCodes { get; } = [];

        public Dictionary<int, string> SheetCodes { get; } = [];

        public Dictionary<int, int> SheetOfTable { get; } = [];

        public Dictionary<int, List<int>> TablesOfSheet { get; } = [];

        public Dictionary<int, int> TableOfColumn { get; } = [];

        public Dictionary<int, List<int>> ColumnsOfTable { get; } = [];

        public Dictionary<(int TableDefId, string Code), int> ColumnByCode { get; } = [];

        /// <summary>✎ P-1129-ACCESS (10-v2.10): місячна колонка → її місяць (1..12); немісячних колонок тут немає.</summary>
        public Dictionary<int, byte> MonthOfColumn { get; } = [];

        /// <summary>
        /// AC-2: код таблиці → по одній таблиці на кожен РІЗНИЙ код аркуша (перша за порядком аркушів — у знімку-обʼєднанні
        /// проєкту це поточна версія). Код не унікальний у версії (<c>T7_00</c> — у двох аркушах), тож «перша таблиця з
        /// кодом» відкривала б чат схованої; та сама таблиця в кількох версіях проєкту неоднозначності не дає.
        /// </summary>
        /// <remarks>The current version answers only a question without a month; that of a month is answered by the version of the month (<see cref="TableOfVersion"/>).</remarks>
        public Dictionary<string, List<int>> TablesByCode { get; } = new(StringComparer.Ordinal);

        /// <summary>Sheets and tables by their codes with the version: only for a snapshot that joins several versions of a project.</summary>
        public Dictionary<(string Sheet, int VersionId), int> SheetOfVersion { get; } = [];

        /// <inheritdoc cref="SheetOfVersion"/>
        public Dictionary<(string Sheet, string Table, int VersionId), int> TableOfVersion { get; } = [];

        /// <inheritdoc cref="SheetOfVersion"/>
        public Dictionary<int, int> VersionOfTable { get; } = [];

        /// <inheritdoc cref="SheetOfVersion"/>
        public Dictionary<int, int> VersionOfSheet { get; } = [];

        /// <inheritdoc cref="SheetOfVersion"/>
        public Dictionary<int, string> ColumnCodes { get; } = [];

        /// <summary>The versions the snapshot joins; empty - it is of one.</summary>
        public required int[] Versions { get; init; }

        public static Structure For(TemplateVersionSnapshot snapshot)
        {
            var signature = SignatureOf(snapshot);
            if (Cache.TryGetValue(snapshot, out var known) && known.Signature == signature)
            {
                return known;
            }

            var joins = snapshot.VersionsByMonth.Count > 0;
            var built = new Structure
            {
                Signature = signature,
                Versions = joins ? [.. snapshot.VersionsByMonth.Select(v => v.TemplateVersionId).Append(snapshot.TemplateVersionId).Distinct()] : [],
            };
            var sheetCodesOfTable = new HashSet<(string TableCode, string SheetCode)>();
            foreach (var sheet in snapshot.Sheets)
            {
                built.SheetCodes[sheet.Id] = sheet.Code;
                if (joins)
                {
                    built.VersionOfSheet[sheet.Id] = sheet.TemplateVersionId;
                    built.SheetOfVersion.TryAdd((sheet.Code, sheet.TemplateVersionId), sheet.Id);
                    foreach (var table in sheet.Tables)
                    {
                        built.TableOfVersion.TryAdd((sheet.Code, table.Code, sheet.TemplateVersionId), table.Id);
                        built.VersionOfTable[table.Id] = sheet.TemplateVersionId;
                    }
                }

                built.TablesOfSheet[sheet.Id] = [.. sheet.Tables.Select(t => t.Id)];

                foreach (var table in sheet.Tables)
                {
                    built.SheetOfTable[table.Id] = sheet.Id;
                    built.TableCodes[table.Id] = table.Code;
                    string tableCode = table.Code;
                    if (!built.TablesByCode.TryGetValue(tableCode, out var sameCode))
                    {
                        sameCode = [];
                        built.TablesByCode[tableCode] = sameCode;
                    }

                    // Одна таблиця на КОД АРКУША: знімок-обʼєднання проєкту (ProjectReadSnapshots.Merge) несе ту саму
                    // таблицю кожної версії з різними id — це не неоднозначність; першою йде поточна версія.
                    if (sheetCodesOfTable.Add((tableCode, sheet.Code)))
                    {
                        sameCode.Add(table.Id);
                    }

                    var columns = new List<int>(table.Columns.Count);

                    foreach (var column in table.Columns)
                    {
                        built.TableOfColumn[column.Id] = table.Id;
                        built.ColumnByCode[(table.Id, column.Code)] = column.Id;
                        if (joins)
                        {
                            built.ColumnCodes[column.Id] = column.Code;
                        }

                        if (column.IsMonthColumn && column.MonthNumber is { } month)
                        {
                            built.MonthOfColumn[column.Id] = month;
                        }

                        columns.Add(column.Id);
                    }

                    built.ColumnsOfTable[table.Id] = columns;
                }
            }

            Cache.AddOrUpdate(snapshot, built);
            return built;
        }

        /// <summary>Аркуші й таблиці з кодами та кількість колонок: без алокацій, O(таблиць).</summary>
        private static long SignatureOf(TemplateVersionSnapshot snapshot)
        {
            long signature = 17;
            foreach (var sheet in snapshot.Sheets)
            {
                string sheetCode = sheet.Code;
                signature = (signature * 31) + sheet.Id;
                signature = (signature * 31) + StringComparer.Ordinal.GetHashCode(sheetCode);
                foreach (var table in sheet.Tables)
                {
                    string tableCode = table.Code;
                    signature = (signature * 31) + table.Id;
                    signature = (signature * 31) + StringComparer.Ordinal.GetHashCode(tableCode);
                    signature = (signature * 31) + table.Columns.Count;
                }
            }

            return signature;
        }
    }

    /// <summary>Будує межі читання документа для профілю.</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="snapshot">Знімок структури версії шаблону документа.</param>
    /// <remarks>
    /// ⚠ Межі без періоду: роль, звужена періодами (D-214), у них нижче рівня
    /// документа не відкриває нічого — період називає <see cref="InPeriod"/>.
    /// </remarks>
    /// <para>
    /// ⛔ Без власника документа: у проєкті режиму власника рольові гранти тут не діють (закрито). Шлях, що знає
    /// документ, кличе перевантаження з <c>documentOwnerUserId</c> (сторож <c>OwnerAwareAccessContextTests</c>).
    /// </para>
    public static DocumentReadScope For(AccessProfile profile, int projectId, TemplateVersionSnapshot snapshot)
        => ForParticipant(profile, projectId, snapshot, grants: null, documentOwnerUserId: null, documentId: null);

    /// <summary>Те саме з власником документа (режим власника, P-1129-ACCESS).</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="snapshot">Знімок структури версії шаблону документа.</param>
    /// <param name="documentOwnerUserId">Власник документа; <c>null</c> — невідомий.</param>
    /// <param name="documentId">The document; <c>null</c> - not known, or the limits are shared by several documents.</param>
    public static DocumentReadScope For(
        AccessProfile profile, int projectId, TemplateVersionSnapshot snapshot, int? documentOwnerUserId, long? documentId)
        => ForParticipant(profile, projectId, snapshot, grants: null, documentOwnerUserId, documentId);

    /// <summary>Те саме з наданнями учасника цього документа (D-443).</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="snapshot">Знімок структури версії шаблону документа.</param>
    /// <param name="grants">
    /// Діючі надання користувача В ЦЬОМУ документі (<see cref="DocumentParticipation.Active"/>); <c>null</c> чи
    /// порожньо — лише ролі. ⛔ Межі з наданнями — межі ОДНОГО документа: ділити їх між документами проєкту не можна.
    /// </param>
    public static DocumentReadScope ForParticipant(
        AccessProfile profile, int projectId, TemplateVersionSnapshot snapshot, IReadOnlyList<ParticipationGrant>? grants)
        => ForParticipant(profile, projectId, snapshot, grants, documentOwnerUserId: null, documentId: null);

    /// <summary>Те саме з власником документа (режим власника, P-1129-ACCESS).</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="snapshot">Знімок структури версії шаблону документа.</param>
    /// <param name="grants">Діючі надання користувача в цьому документі; <c>null</c> — лише ролі.</param>
    /// <param name="documentOwnerUserId">Власник документа; <c>null</c> — невідомий (у режимі власника — гранти не діють).</param>
    /// <param name="documentId">The document; <c>null</c> - not known, or the limits are shared by several documents.</param>
    public static DocumentReadScope ForParticipant(
        AccessProfile profile, int projectId, TemplateVersionSnapshot snapshot, IReadOnlyList<ParticipationGrant>? grants,
        int? documentOwnerUserId, long? documentId)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(snapshot);

        return new DocumentReadScope(profile, projectId, snapshot, period: null, grants ?? NoGrants, documentOwnerUserId, documentId);
    }

    private static readonly IReadOnlyList<ParticipationGrant> NoGrants = [];

    /// <summary>✎ D-461: проєкт документа — для проєктних прав зрізу (<c>Document.OverrideFormula</c>).</summary>
    public int ProjectId => _projectId;

    /// <summary>Owner of the document that these limits are for; <c>null</c> - the owner was not named.</summary>
    public int? OwnerUserId => _ownerUserId;

    /// <summary>The document that these limits are for, or one of those that share them; <c>null</c> - none was named.</summary>
    public long? DocumentId => _documentId;

    /// <summary>Чи враховано в межах надання учасника документа (D-443).</summary>
    public bool HasParticipation => _grants.Count > 0;

    /// <summary>
    /// Whether these limits can differ between periods: a role limited to months or sheets, a grant to a participant, a project
    /// where the owner decides, months on different versions of the template with something closed. <c>false</c> - every period has the same limits, so whose month a column belongs to changes nothing.
    /// </summary>
    public bool DependsOnPeriod
        => IsLimitedToMonths || (_versions.Length > 1 && ClosesSomething);

    /// <summary>
    /// The same within one year: months of a year that stands on one version have the same limits, so for a column whose value another month of the year keeps the
    /// month matters only where a role does, or where the version changes within the year.
    /// </summary>
    /// <param name="year">Year.</param>
    public bool DependsOnPeriodOf(int year)
        => IsLimitedToMonths
           || (_versions.Length > 1 && Enumerable.Range(1, 12).Select(m => VersionOf(PeriodKey.Create(year, m))).Distinct().Skip(1).Any() && ClosesSomething);

    /// <summary>The limits have parts that are for some months only, whatever the versions are.</summary>
    private bool IsLimitedToMonths
        => _grants.Count > 0
           || _profile.IsOwnerScoped(_projectId)
           || Layers.Count > 0;

    /// <summary>The roles limited to sheets or periods that these limits depend on.</summary>
    private IReadOnlyList<NarrowedAccess> Layers => _layers ??= _profile.NarrowedLayersFor(_projectId, _ownerUserId, _documentId);

    private IReadOnlyList<NarrowedAccess>? _layers;

    /// <summary>Whether a role that these limits depend on is for some periods only.</summary>
    public bool HasRolesOfPeriods => Layers.Any(l => l.PeriodFrom is not null || l.PeriodTo is not null);

    /// <summary>Ті самі межі, але про дані конкретного періоду (D-214).</summary>
    /// <param name="period">Період, про дані якого питають.</param>
    /// <returns>Нові межі; ці лишаються незмінними.</returns>
    /// <remarks>
    /// ⚠ Окремий крок, а не параметр служби: межі без періоду — закриті для
    /// ролі, звуженої періодами, тож шлях, що період знає, мусить його назвати.
    /// Шлях, що не знає (історія комірки, порівняння версій), лишається
    /// закритим — безпечний бік.
    /// </remarks>
    public DocumentReadScope InPeriod(PeriodKey period)
    {
        // ⚠ b25: ті самі межі в тому самому періоді — той самий екземпляр (рішення вже в ньому): межі діляться між
        // документами переліку з однаковими наданнями, і період на кожен документ не множить обходів структури.
        if (!_inPeriod.TryGetValue(period.Value, out var scope))
        {
            _inPeriod[period.Value] = scope = new(_profile, _projectId, _snapshot, period, _grants, _ownerUserId, _documentId)
            {
                // What the rights close by themselves is the same in every period unless a role or an assignment names periods.
                _sameInEveryPeriod = IsLimitedToMonths || _closedMore ? null : _sameInEveryPeriod ?? this,
            };
        }

        return scope;
    }

    /// <summary>
    /// The same limits over the structure of one version alone. For what was kept in a version that the project may have left: these limits need not know its
    /// parts, but the parts have limits of their own.
    /// </summary>
    /// <param name="version">Snapshot of that version.</param>
    public DocumentReadScope Of(TemplateVersionSnapshot version) => new(_profile, _projectId, version, _period, _grants, _ownerUserId, _documentId);

    private readonly Dictionary<int, DocumentReadScope> _inPeriod = [];

    /// <summary>
    /// The different limits of the twelve months of a year, for a question whether ANY month closes something. Months with the same limits are
    /// there once, so they are worked out once for all documents these limits are about. Kept with these limits only, never between requests.
    /// </summary>
    /// <param name="year">Year.</param>
    /// <remarks>
    /// Without a participation, and where the owner does not decide, a period enters the decision only by the role layers that cover it
    /// (<see cref="NarrowedAccess.CoversPeriod"/>): the same layers, the same limits; without such layers this holds where the owner decides too.
    /// In the other cases the month of a column counts as well, so every month stands for itself. The period of the limits given back may be another month with the same limits: ask only what is closed.
    /// </remarks>
    public IReadOnlyList<DocumentReadScope> LimitsOfYear(int year)
    {
        if (_limitsOfYear.TryGetValue(year, out var known))
        {
            return known;
        }

        var months = Enumerable.Range(1, 12).Select(m => PeriodKey.Create(year, m));
        var layers = Layers;
        List<DocumentReadScope> limits;
        if (_grants.Count > 0 || (layers.Count > 0 && _profile.IsOwnerScoped(_projectId)))
        {
            limits = [.. months.Select(InPeriod)];
        }
        else
        {
            // Months on different versions of the template differ for a question by a code.
            string Covering(PeriodKey period)
                => FormattableString.Invariant($"{VersionOf(period)}:{string.Concat(layers.Select(l => l.CoversPeriod(period) ? '1' : '0'))}");

            // The month these limits are of: what is known about it already is not worked out again.
            var own = _period is { } mine && !_closedMore ? Covering(mine) : null;
            limits = [.. months.DistinctBy(Covering).Select(m => Covering(m) == own ? this : InPeriod(m))];
        }

        return _limitsOfYear[year] = limits;
    }

    private readonly Dictionary<int, IReadOnlyList<DocumentReadScope>> _limitsOfYear = [];

    /// <summary>Limits made by <see cref="Without"/>: they close more than the rights of the period do.</summary>
    private bool _closedMore;

    /// <summary>
    /// The spans of months in which the limits are the same, each with its limits; together they are all months. For an answer that is not
    /// about one month: limits without a period don't know a role layer that is limited to months, nor the version of a month. One span - the limits do not
    /// differ.
    /// </summary>
    /// <remarks>No query: the edges are those of the layers, of the participations and of the versions. A span never crosses the year of an edge, because
    /// the month of a column is a month of the year of its period.</remarks>
    public IReadOnlyList<(int From, int To, DocumentReadScope Scope)> MonthSpans()
    {
        var starts = new SortedSet<int>();
        void Edge(int key)
        {
            var year = key / 100;
            starts.Add((year * 100) + 1);
            starts.Add(key);
            starts.Add(((year + 1) * 100) + 1);
        }

        foreach (var layer in Layers)
        {
            if (layer.PeriodFrom is { } from)
            {
                Edge(from.Value);
            }

            if (layer.PeriodTo is { } to)
            {
                Edge(to.Value + 1);
            }
        }

        foreach (var grant in _grants)
        {
            if (grant.Period is { } period)
            {
                Edge(period.Value);
                Edge(period.Value + 1);
            }
        }

        // A role limited to months may go over a change of the version, and what it closes is not known without a month.
        if (_versions.Length > 1 && DependsOnPeriod)
        {
            foreach (var entry in _snapshot.VersionsByMonth.Where(v => new PeriodKey(v.FromPeriodKey).IsValid))
            {
                Edge(entry.FromPeriodKey);
            }
        }

        if (starts.Count == 0)
        {
            return [(0, int.MaxValue, this)];
        }

        int[] keys = [.. starts];
        var spans = new List<(int From, int To, DocumentReadScope Scope)>(keys.Length + 1)
        {
            (0, keys[0] - 1, InPeriod(new PeriodKey(keys[0] - 100))),
        };
        for (var i = 0; i < keys.Length; i++)
        {
            spans.Add((keys[i], i + 1 < keys.Length ? keys[i + 1] - 1 : int.MaxValue, InPeriod(new PeriodKey(keys[i]))));
        }

        return spans;
    }

    /// <summary>The same limits with some columns closed as well (Q-17: columns whose owner month the reader may not see).</summary>
    /// <param name="columnDefIds">Columns to close.</param>
    /// <returns>These limits when there is nothing to close; otherwise new ones, for this period only: <see cref="InPeriod"/> of the result
    /// is about another period and does not carry them over.</returns>
    public DocumentReadScope Without(IReadOnlyCollection<int> columnDefIds)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        if (columnDefIds.Count == 0)
        {
            return this;
        }

        var narrowed = new DocumentReadScope(_profile, _projectId, _snapshot, _period, _grants, _ownerUserId, _documentId) { _closedMore = true };
        foreach (var id in columnDefIds)
        {
            narrowed._columns[id] = false;
        }

        return narrowed;
    }

    /// <summary>Чи бачить профіль ресурс аркуша — з кодом аркуша й періодом (D-214) і наданнями учасника (D-443).</summary>
    private bool Readable(int sheetDefId, int tableDefId, int columnDefId)
        => Readable(sheetDefId, tableDefId, columnDefId, _period);

    private bool Readable(int sheetDefId, int tableDefId, int columnDefId, PeriodKey? period)
    {
        var sheetCode = _sheetCodes.GetValueOrDefault(sheetDefId);
        return EditRules.CanReadIn(
            _profile, _projectId, sheetDefId, sheetCode, tableDefId, columnDefId, period,
            ParticipationAt(sheetCode, tableDefId, columnDefId, period), _ownerUserId, _documentId,
            columnDefId != 0 && _monthOfColumn.TryGetValue(columnDefId, out var month) ? month : null);
    }

    /// <summary>
    /// ✎ P-1201-LIMITS: ті самі межі для документа ІНШОГО власника того самого зрізу «проєкт × шаблон» — межі фільтрів переліку,
    /// коли документи проєкту відкриває звужена роль заступника чи супервізора (зразок зрізу може бути власним документом читача).
    /// </summary>
    public DocumentReadScope ForOtherOwner()
        => new(_profile, _projectId, _snapshot, _period, NoGrants, ownerUserId: null, documentId: null);

    // ⚠ b25: рішення меж незмінні, а «що сховано» питають кілька разів за запит (десятки тисяч колонок багатоверсійного
    // проєкту) — обхід структури один раз.
    private IReadOnlyList<int>? _hiddenSheets;
    private IReadOnlyList<int>? _hiddenTables;
    private IReadOnlyList<int>? _hiddenColumns;

    private readonly Dictionary<(int TableDefId, int Period), bool> _tablesInPeriod = [];

    /// <summary>Чи бачить профіль таблицю за КОДОМ (без періоду, як <see cref="CanReadTable"/>).</summary>
    /// <param name="tableCode">Код таблиці; невідомий знімку — невидима.</param>
    /// <remarks>
    /// ⛔ AC-2: код, що належить КІЛЬКОМ таблицям знімка (<c>T7_00</c> у двох аркушах), видимий лише коли видимі ВСІ
    /// таблиці з ним (закрито за замовчуванням): чат адресується кодом, і заборона на аркуш однієї з таблиць інакше
    /// обходилась би через іншу.
    /// </remarks>
    public bool CanReadTableCode(string tableCode)
        => TableIdsOf(tableCode) is { } ids && CanReadAll(ids, _period, CanReadTable);

    /// <summary>Коди всіх таблиць структури (видимих чи ні).</summary>
    public IReadOnlyCollection<string> TableCodes() => [.. _tableCodes.Values.Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// Аркуш шаблону, якому належить таблиця з цим кодом; <c>null</c> — знімок такої таблиці не знає або код
    /// неоднозначний (кілька таблиць у різних аркушах, AC-2) (TC02).
    /// </summary>
    /// <param name="tableCode">Код таблиці.</param>
    public int? SheetDefIdOfTableCode(string tableCode)
        => TableIdsOf(tableCode) is [var id] && _sheetOfTable.TryGetValue(id, out var sheetDefId) ? sheetDefId : null;

    /// <summary>
    /// ✎ P-1129-ACCESS (порція 6): коди аркушів, у яких є таблиця з цим кодом (перший — поточної версії); порожньо — коду
    /// немає; більше одного — код неоднозначний і чат адресується парою «аркуш, таблиця».
    /// </summary>
    /// <param name="tableCode">Код таблиці.</param>
    public IReadOnlyList<string> SheetCodesOfTableCode(string tableCode)
        => TableIdsOf(tableCode) is { } ids
            ? [.. ids.Select(id => _sheetCodes[_sheetOfTable[id]]).Distinct(StringComparer.Ordinal)]
            : [];

    /// <summary>✎ Порція 6: аркуш шаблону таблиці з цим кодом САМЕ в цьому аркуші; <c>null</c> — такої пари немає.</summary>
    /// <param name="tableCode">Код таблиці.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    public int? SheetDefIdOfTableCode(string tableCode, string sheetCode)
        => TableIdIn(tableCode, sheetCode) is { } id ? _sheetOfTable[id] : null;

    /// <summary>✎ Порція 6: чи бачить профіль таблицю з кодом САМЕ в цьому аркуші (без періоду).</summary>
    /// <param name="tableCode">Код таблиці.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    public bool CanReadTableCode(string tableCode, string sheetCode)
        => TableIdIn(tableCode, sheetCode) is { } id && CanReadAll([id], _period, CanReadTable);

    /// <summary>✎ Порція 6: те саме в періоді (роль чи надання, звужені періодами).</summary>
    /// <param name="tableCode">Код таблиці.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <param name="period">Період.</param>
    public bool CanReadTableCodeIn(string tableCode, string sheetCode, PeriodKey period)
        => TableIdIn(tableCode, sheetCode) is { } id && CanReadAll([id], period, t => CanReadTableIn(t, period));

    /// <summary>The version of the template that the project stands on in the month; <c>null</c> - no month, or the project has one version.</summary>
    private int? VersionOf(PeriodKey? period)
        => period is { } month && _snapshot.VersionsByMonth.Count > 0
            ? ProjectVersionTimeline.VersionOf(_snapshot.VersionsByMonth, month.Value, _snapshot.TemplateVersionId)
            : null;

    /// <summary>
    /// Whether the tables of a code can be read in the month: those of the version of the month, for the versions of a project repeat the codes, and each has
    /// limits of its own. Without a month, or where the project has one version, the tables themselves.
    /// </summary>
    private bool CanReadAll(IReadOnlyList<int> tableDefIds, PeriodKey? period, Func<int, bool> canRead)
    {
        if (VersionOf(period) is not { } version)
        {
            return tableDefIds.All(canRead);
        }

        var there = TablesUnder(tableDefIds, version);
        return there.Count > 0 ? there.All(canRead) : NothingIsHiddenIn(period!.Value);
    }

    /// <summary>
    /// The tables of the version that stand under the codes of these, and those that a move of the project renamed to or from one under these codes. Where a
    /// code was given up and used again both are there, and both have to be readable.
    /// </summary>
    private HashSet<int> TablesUnder(IReadOnlyList<int> tableDefIds, int version)
    {
        var there = new HashSet<int>();
        foreach (var (id, own) in OnEachVersion(tableDefIds))
        {
            there.UnionWith(own == version ? [id] : TablesThere(id, version));
        }

        return there;
    }

    /// <summary>The tables under the paths of these in every version, with the version.</summary>
    private IEnumerable<(int TableDefId, int VersionId)> OnEachVersion(IReadOnlyList<int> tableDefIds)
        => from path in tableDefIds.Select(id => (Sheet: _sheetCodes[_sheetOfTable[id]], Table: _tableCodes[id])).Distinct()
           from version in _versions
           where _tableOfVersion.ContainsKey((path.Sheet, path.Table, version))
           select (_tableOfVersion[(path.Sheet, path.Table, version)], version);

    /// <summary>The sheets that stand under the code in the version of the month, those its tables went to as well; empty - it has none.</summary>
    /// <param name="sheetCode">Code of a sheet in any version of the project.</param>
    public IReadOnlyCollection<int> SheetsUnder(string sheetCode)
        => _version is not { } version
            ? [.. _sheetCodes.Where(s => s.Value == sheetCode).Select(s => s.Key)]
            : [.. _versions.Where(v => _sheetOfVersion.ContainsKey((sheetCode, v))).Select(v => (Id: _sheetOfVersion[(sheetCode, v)], Version: v))
                .SelectMany(s => s.Version == version ? [s.Id] : SheetsThere(s.Id, version)).Distinct()];

    /// <summary>What a table is in the version: by the renames of the project where they speak of it, else under the same codes. Empty - nothing known.</summary>
    private IReadOnlyCollection<int> TablesThere(int tableDefId, int version)
        => _snapshot.RenamedTables.TryGetValue(tableDefId, out var same)
            ? [.. same.Where(t => _versionOfTable.TryGetValue(t, out var own) && own == version)]
            : _tableOfVersion.TryGetValue((_sheetCodes[_sheetOfTable[tableDefId]], _tableCodes[tableDefId], version), out var there) ? [there] : [];

    /// <summary>The same of a column.</summary>
    private IReadOnlyCollection<int> ColumnsThere(int columnDefId, int version)
        => _snapshot.RenamedColumns.TryGetValue(columnDefId, out var same)
            ? [.. same.Where(c => _tableOfColumn.TryGetValue(c, out var table) && _versionOfTable[table] == version)]
            : [.. TablesThere(_tableOfColumn[columnDefId], version)
                .Where(t => _columnByCode.ContainsKey((t, _columnCodes[columnDefId]))).Select(t => _columnByCode[(t, _columnCodes[columnDefId])])];

    /// <summary>
    /// The same of a sheet. A move finds sheets by their code alone and renames none; a pair of tables leads to another sheet only where a table went to one.
    /// </summary>
    private HashSet<int> SheetsThere(int sheetDefId, int version)
    {
        var there = _tablesOfSheet[sheetDefId].Where(_snapshot.RenamedTables.ContainsKey).SelectMany(t => TablesThere(t, version)).Select(t => _sheetOfTable[t]).ToHashSet();
        if (_sheetOfVersion.TryGetValue((_sheetCodes[sheetDefId], version), out var same))
        {
            there.Add(same);
        }

        return there;
    }

    /// <summary>
    /// ⛔ The rule of the versions, the only one: what a part of another version is in the version of the month has to be readable as well. When that is not known,
    /// the part is readable only for who has nothing closed in the month.
    /// </summary>
    /// <param name="kind">What the part is.</param>
    /// <param name="id">Part of the structure.</param>
    /// <param name="own">Its version.</param>
    private bool ThereToo(PartKind kind, int id, int own)
    {
        if (_version is not { } version || own == version)
        {
            return true;
        }

        if (!_thereToo.TryGetValue((kind, id), out var readable))
        {
            var (there, itself) = kind switch
            {
                PartKind.Sheet => ((IReadOnlyCollection<int>)SheetsThere(id, version), (Func<int, bool>)SheetItself),
                PartKind.Table => (TablesThere(id, version), (Func<int, bool>)TableItself),
                _ => (ColumnsThere(id, version), (Func<int, bool>)ColumnItself),
            };
            _thereToo[(kind, id)] = readable = there.Count > 0 ? there.All(itself) : !ClosesSomething;
        }

        return readable;
    }

    /// <summary>Whether the limits close a part of any version by itself, without <see cref="ThereToo"/>, which asks this.</summary>
    /// <remarks>
    /// The rights answer first: where they name no part of this structure, all its parts are as the project is, so one sheet answers for them. Only a reader with
    /// a denial or a grant on a part, or with limits by month, is asked part by part, and once for these limits.
    /// </remarks>
    private bool ClosesSomething => _closesSomething ??= _sameInEveryPeriod?.ClosesSomething ?? (!_profile.AdministersAll && (NamesNoPart
        ? _sheetCodes.Count > 0 && !Readable(_sheetCodes.Keys.First(), tableDefId: 0, columnDefId: 0)
        : _sheetCodes.Keys.Any(id => !SheetItself(id)) || _sheetOfTable.Keys.Any(id => !TableItself(id)) || _tableOfColumn.Keys.Any(id => !ColumnItself(id))));

    private bool? _closesSomething;

    /// <summary>The limits this period was taken from, when they answer <see cref="ClosesSomething"/> for it too: the structure is gone over once, not once a period.</summary>
    private DocumentReadScope? _sameInEveryPeriod;

    /// <summary>No denial and no grant of the reader is about a sheet, a table or a column of this structure, and nothing depends on the month.</summary>
    private bool NamesNoPart
    {
        get
        {
            if (IsLimitedToMonths || _closedMore)
            {
                return false;
            }

            IEnumerable<string> named = _profile.Grants.Keys.Concat(_profile.Denies);
            if (_profile.Scoped.TryGetValue(_projectId, out var scoped))
            {
                named = named.Concat(scoped.Grants.Keys).Concat(scoped.Denies);
            }

            return !named.Any(IsPart);
        }
    }

    /// <summary>Whether a key of the rights (<c>Table:5</c>) names a part of this structure; one that cannot be read counts as such.</summary>
    private bool IsPart(string key)
    {
        var colon = key.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0 || !Enum.TryParse<ResourceKind>(key.AsSpan(0, colon), out var kind)
            || !int.TryParse(key.AsSpan(colon + 1), System.Globalization.CultureInfo.InvariantCulture, out var id))
        {
            return true;
        }

        return kind switch
        {
            ResourceKind.Sheet => _sheetCodes.ContainsKey(id),
            ResourceKind.Table => _sheetOfTable.ContainsKey(id),
            ResourceKind.Column => _tableOfColumn.ContainsKey(id),
            _ => false,
        };
    }

    /// <summary>
    /// The version of the month has nothing under a code of the project, and no rename leads there. Another version does not answer for it, so only who has
    /// nothing closed in the month may see what it names.
    /// </summary>
    private bool NothingIsHiddenIn(PeriodKey period) => !InPeriod(period).ClosesSomething;

    private int? TableIdIn(string tableCode, string sheetCode)
    {
        foreach (var id in TableIdsOf(tableCode) ?? [])
        {
            if (string.Equals(_sheetCodes[_sheetOfTable[id]], sheetCode, StringComparison.Ordinal))
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>Чи знає знімок таблицю з таким кодом (видима вона чи ні).</summary>
    /// <param name="tableCode">Код таблиці.</param>
    public bool KnowsTableCode(string tableCode) => TableIdsOf(tableCode) is not null;

    /// <summary>
    /// Те саме, що <c>InPeriod(period).CanReadTable</c>, але БЕЗ побудови нової області: індекси знімка спільні,
    /// рішення кешується по парі «таблиця × період» (чат таблиці, роль, звужена періодами).
    /// </summary>
    /// <param name="tableCode">Код таблиці.</param>
    /// <param name="period">Період.</param>
    /// <remarks>⛔ AC-2: неоднозначний код — лише коли кожна таблиця з ним читається в періоді (як <see cref="CanReadTableCode(string)"/>).</remarks>
    public bool CanReadTableCodeIn(string tableCode, PeriodKey period)
        => TableIdsOf(tableCode) is { } ids && CanReadAll(ids, period, t => CanReadTableIn(t, period));

    private bool CanReadTableIn(int tableDefId, PeriodKey period)
    {
        if (_tablesInPeriod.TryGetValue((tableDefId, period.Value), out var known))
        {
            return known;
        }

        var readable = _sheetOfTable.TryGetValue(tableDefId, out var sheetDefId)
                       && (Readable(sheetDefId, tableDefId, columnDefId: 0, period)
                           || _columnsOfTable[tableDefId].Exists(c => Readable(sheetDefId, tableDefId, c, period)));

        _tablesInPeriod[(tableDefId, period.Value)] = readable;
        return readable;
    }

    /// <summary>Усі таблиці знімка з цим кодом; <c>null</c> — код невідомий. ⛔ Список спільний (P-6) — лише читати.</summary>
    private List<int>? TableIdsOf(string tableCode)
        => _tablesByCode.TryGetValue(tableCode, out var ids) ? ids : null;

    /// <summary>
    /// D-443: рівень з надань учасника для ресурсу: аркуш цілком (<paramref name="tableDefId"/> = 0) відкриває
    /// будь-яке надання на аркуш чи його таблицю — щоб аркуш з'явився; таблицю й колонку — лише надання, що
    /// покриває саме цю таблицю (решта таблиць аркуша лишається схованою).
    /// </summary>
    /// <remarks>
    /// ✎ P-1129-ACCESS (10-v2.10): місячну колонку іншого місяця, ніж місяць надання, надання не відкриває — у проєкті
    /// режиму власника (Legacy — без змін поведінки, §6 дизайну).
    /// </remarks>
    private GrantLevel ParticipationAt(string? sheetCode, int tableDefId, int columnDefId, PeriodKey? period)
    {
        if (_grants.Count == 0)
        {
            return GrantLevel.None;
        }

        if (tableDefId == 0)
        {
            return DocumentParticipation.OpensSheet(_grants, sheetCode, period) ? GrantLevel.Read : GrantLevel.None;
        }

        var tableCode = _tableCodes.GetValueOrDefault(tableDefId);
        return tableCode is null
            ? GrantLevel.None
            : DocumentParticipation.LevelAtColumn(
                _grants, sheetCode, tableCode, period,
                columnDefId != 0 && _profile.IsOwnerScoped(_projectId) && _monthOfColumn.TryGetValue(columnDefId, out var month)
                    ? month
                    : null);
    }

    /// <summary>Чи бачить профіль колонку (і, отже, її значення).</summary>
    /// <param name="columnDefId">Колонка версії шаблону.</param>
    public bool CanReadColumn(int columnDefId)
        => ColumnItself(columnDefId)
           && (_version is null || ThereToo(PartKind.Column, columnDefId, _versionOfTable[_tableOfColumn[columnDefId]]));

    private bool ColumnItself(int columnDefId)
    {
        if (_columns.TryGetValue(columnDefId, out var known))
        {
            return known;
        }

        var readable = _tableOfColumn.TryGetValue(columnDefId, out var tableDefId)
                       && Readable(_sheetOfTable[tableDefId], tableDefId, columnDefId);

        _columns[columnDefId] = readable;
        return readable;
    }

    /// <summary>
    /// Whether a record under this column may be shown when the reader sees the column that it became: the versions of the project may both be in use, and the
    /// column of the other one has limits of its own. A column of a version that the project uses no more has none, and goes by the one it became.
    /// </summary>
    /// <param name="columnDefId">Column that the lineage of a readable column names.</param>
    public bool MayShowColumn(int columnDefId) => !_tableOfColumn.ContainsKey(columnDefId) || CanReadColumn(columnDefId);

    /// <summary>The same of a table.</summary>
    /// <param name="tableDefId">Table that the lineage of a readable table names.</param>
    public bool MayShowTable(int tableDefId) => !_sheetOfTable.ContainsKey(tableDefId) || CanReadTable(tableDefId);

    /// <summary>Чи бачить профіль таблицю цілком.</summary>
    /// <param name="tableDefId">Таблиця версії шаблону.</param>
    /// <remarks>
    /// ⚠ Таблиця видима, коли видима вона сама АБО бодай одна її колонка:
    /// дрібніший грант на колонку може відкрити її під таблицею, де
    /// найдрібніший оголошений рівень — <c>None</c>. Заборона ж на аркуш чи
    /// таблицю закриває і таблицю, і кожну її колонку.
    /// </remarks>
    public bool CanReadTable(int tableDefId)
        => TableItself(tableDefId) && (_version is null || ThereToo(PartKind.Table, tableDefId, _versionOfTable[tableDefId]));

    private bool TableItself(int tableDefId)
    {
        if (_tables.TryGetValue(tableDefId, out var known))
        {
            return known;
        }

        var readable = _sheetOfTable.TryGetValue(tableDefId, out var sheetDefId)
                       && (Readable(sheetDefId, tableDefId, columnDefId: 0)
                           || _columnsOfTable[tableDefId].Exists(ColumnItself));

        _tables[tableDefId] = readable;
        return readable;
    }

    /// <summary>
    /// Чи бачить профіль аркуш: перегляд, а не дані — версії, події й журнал, що називають
    /// аркуш (його код, автора, час), показуються лише тому, хто його бачить (L1-18).
    /// </summary>
    /// <param name="sheetDefId">Аркуш версії шаблону.</param>
    /// <remarks>
    /// ⚠ Та сама семантика, що в таблиці: <c>Deny</c> на аркуш (чи проєкт) закриває аркуш; аркуш,
    /// усі таблиці якого закриті (заборона на кожну або на всі їхні колонки), теж закритий — нічого
    /// з його вмісту питальний не бачить. Аркуш без таблиць видимий, коли видимий сам.
    /// Аркуш, невідомий знімку (версія з іншого шаблону), вирішується лише за власною забороною
    /// (код невідомий — звужена ролі область його не відкриває).
    /// </remarks>
    public bool CanReadSheet(int sheetDefId)
        => SheetItself(sheetDefId)
           && (_version is null || !_versionOfSheet.TryGetValue(sheetDefId, out var own)
               || (ThereToo(PartKind.Sheet, sheetDefId, own) && (_tablesOfSheet[sheetDefId] is not { Count: > 0 } tables || tables.Exists(CanReadTable))));

    private bool SheetItself(int sheetDefId)
    {
        if (!_sheets.TryGetValue(sheetDefId, out var readable))
        {
            _sheets[sheetDefId] = readable = DecideSheet(sheetDefId);
        }

        return readable;
    }

    private bool DecideSheet(int sheetDefId)
    {
        if (!Readable(sheetDefId, tableDefId: 0, columnDefId: 0))
        {
            return false;
        }

        return !_tablesOfSheet.TryGetValue(sheetDefId, out var tables)
               || tables.Count == 0
               || tables.Exists(TableItself);
    }

    /// <summary>
    /// Whether the profile sees every table and column of the sheet. Without that, who changed the sheet and when is not told: the change
    /// may lie in what is closed (the refusal of a submission keeps it back for the same reason).
    /// </summary>
    /// <param name="sheetDefId">
    /// Sheet; one the snapshot does not know is not seen as a whole. Of another version than that of the month: what it is there has to be seen as a whole too.
    /// </param>
    public bool SeesWholeSheet(int sheetDefId)
        => _sheetCodes.ContainsKey(sheetDefId) && CanReadSheet(sheetDefId)
           && (_version is not { } version || _versionOfSheet[sheetDefId] == version || SheetsThere(sheetDefId, version).All(SeesWholeSheet))
           && (!_tablesOfSheet.TryGetValue(sheetDefId, out var tables)
               || tables.TrueForAll(t => CanReadTable(t) && _columnsOfTable[t].TrueForAll(CanReadColumn)));

    /// <summary>Whether the sheet is seen in this month and in that of a change: the month of the change is told only then.</summary>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="changedIn">Month the changed value is kept under; <c>null</c> - only this month is asked.</param>
    public bool CanReadSheet(int sheetDefId, int? changedIn)
        => CanReadSheet(sheetDefId) && (changedIn is not { } month || InPeriod(new PeriodKey(month)).CanReadSheet(sheetDefId));

    /// <summary>
    /// <see cref="SeesWholeSheet(int)"/> for a change that lies in another month: the sheet has to be seen as a whole in this month and in that one.
    /// </summary>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="changedIn">Month the changed value is kept under; <c>null</c> - some month of the same year, so every one of them is asked.</param>
    /// <remarks>
    /// ⛔ Not the limits without a period: a role that closes something for some months only does not count there, and what it closes would be told.
    /// </remarks>
    public bool SeesWholeSheet(int sheetDefId, int? changedIn)
        => SeesWholeSheet(sheetDefId)
           && (changedIn is { } month
               ? InPeriod(new PeriodKey(month)).SeesWholeSheet(sheetDefId)
               : _period is { } own && Enumerable.Range(1, 12).All(m => InPeriod(PeriodKey.Create(own.Year, m)).SeesWholeSheet(sheetDefId)));

    /// <summary>Те саме за кодом аркуша (журнал погоджень знає код, а не ідентифікатор).</summary>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <remarks>Код, якого знімок не знає, — невидимий (закрито за замовчуванням).</remarks>
    public bool CanReadSheetCode(string sheetCode)
    {
        if (_version is not null)
        {
            var there = SheetsUnder(sheetCode);
            return there.Count > 0 ? there.All(CanReadSheet) : _sheetCodes.ContainsValue(sheetCode) && NothingIsHiddenIn(_period!.Value);
        }

        foreach (var (id, code) in _sheetCodes)
        {
            if (string.Equals(code, sheetCode, StringComparison.Ordinal))
            {
                return CanReadSheet(id);
            }
        }

        return false;
    }

    /// <summary>
    /// Чи бачить профіль місце, про яке говорить повідомлення: таблицю і, коли
    /// названо, колонку за її кодом (так адресують повідомлення валідації).
    /// </summary>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="columnCode">Код колонки; <c>null</c> — рівень рядка чи таблиці.</param>
    /// <remarks>Невідомий у таблиці код — невидимий (закрито за замовчуванням).</remarks>
    public bool CanReadAt(int tableDefId, string? columnCode)
        => CanReadTable(tableDefId)
           && (columnCode is null
               || (_columnByCode.TryGetValue((tableDefId, columnCode), out var columnDefId) && CanReadColumn(columnDefId)));

    /// <summary>Чи бачить профіль колонку <paramref name="columnCode"/> таблиці з кодом <paramref name="tableCode"/> у періоді (D-214).</summary>
    /// <param name="tableCode">Код таблиці; невідомий знімку — невидима.</param>
    /// <param name="columnCode">Код колонки.</param>
    /// <param name="period">Період даних.</param>
    /// <remarks>⛔ AC-2: неоднозначний код таблиці — лише коли колонка читається в КОЖНІЙ таблиці з цим кодом.</remarks>
    public bool CanReadColumnCodeIn(string tableCode, string columnCode, PeriodKey period)
    {
        if (TableIdsOf(tableCode) is not { } ids)
        {
            return false;
        }

        var inPeriod = InPeriod(period);
        if (VersionOf(period) is not { } version)
        {
            return ids.TrueForAll(id => inPeriod.CanReadAt(id, columnCode));
        }

        List<(int ColumnDefId, int VersionId)> known =
        [
            .. OnEachVersion(ids).Where(t => _columnByCode.ContainsKey((t.TableDefId, columnCode)))
                .Select(t => (_columnByCode[(t.TableDefId, columnCode)], t.VersionId)),
        ];
        var there = known.SelectMany(c => c.VersionId == version ? [c.ColumnDefId] : ColumnsThere(c.ColumnDefId, version)).ToHashSet();
        return there.Count > 0
            ? there.All(id => inPeriod.CanReadTable(_tableOfColumn[id]) && inPeriod.CanReadColumn(id))
            : known.Count > 0 && NothingIsHiddenIn(period);
    }

    /// <summary>
    /// F327: may the reader see a column whose id is known, in a period. The id says which version the month is on, so a column renamed by a move
    /// is decided by its own version. A column the structure does not have is decided by the codes, as <see cref="CanReadColumnCodeIn"/> does.
    /// </summary>
    /// <param name="columnDefId">Column of the place; <c>null</c> - not known.</param>
    /// <param name="tableCode">Code of its table.</param>
    /// <param name="columnCode">Code of the column.</param>
    /// <param name="period">Period of the data.</param>
    public bool CanReadColumnIn(int? columnDefId, string tableCode, string columnCode, PeriodKey period)
        => columnDefId is { } id && _tableOfColumn.ContainsKey(id)
            ? InPeriod(period).CanReadColumn(id)
            : CanReadColumnCodeIn(tableCode, columnCode, period);

    /// <summary>Усі таблиці структури (для пошуку прив'язок результатів методологій).</summary>
    public IReadOnlyList<int> TableIds() => [.. _sheetOfTable.Keys.Order()];

    /// <summary>Коди аркушів структури, яких профіль НЕ бачить, — за зростанням (зведення переліку).</summary>
    public IReadOnlyList<string> HiddenSheetCodes()
        => [.. _sheetCodes.Where(s => !CanReadSheet(s.Key)).Select(s => s.Value).Order(StringComparer.Ordinal)];

    /// <summary>Whether the profile sees at least one sheet of the structure; a structure without sheets has nothing to hide.</summary>
    public bool SeesAnySheet() => _sheetCodes.Count == 0 || _sheetCodes.Keys.Any(CanReadSheet);

    /// <summary>Ідентифікатори аркушів структури, яких профіль НЕ бачить, — за зростанням (фільтр переліку за станом).</summary>
    public IReadOnlyList<int> HiddenSheetIds()
        => _hiddenSheets ??= [.. _sheetCodes.Keys.Where(id => !CanReadSheet(id)).Order()];

    /// <summary>Таблиці структури, яких профіль НЕ бачить, — за зростанням.</summary>
    /// <remarks>
    /// Для шляхів, що рахують межі тут, а застосовують деінде: задача експорту
    /// в черзі не знає користувача, тож межі їдуть у її завданні списком.
    /// </remarks>
    public IReadOnlyList<int> HiddenTableIds()
        => _hiddenTables ??= [.. _sheetOfTable.Keys.Where(t => !CanReadTable(t)).Order()];

    /// <summary>Колонки структури, яких профіль НЕ бачить, — за зростанням.</summary>
    public IReadOnlyList<int> HiddenColumnIds()
        => _hiddenColumns ??= [.. _tableOfColumn.Keys.Where(c => !CanReadColumn(c)).Order()];

    /// <summary>Whether a table or a column of the structure is closed: the lists above without making them, up to the first one found.</summary>
    public bool HidesTableOrColumn()
        => _hidesTableOrColumn ??= _sheetOfTable.Keys.Any(t => !CanReadTable(t)) || _tableOfColumn.Keys.Any(c => !CanReadColumn(c));

    private bool? _hidesTableOrColumn;

    /// <summary>Whether anything of the structure is closed: a sheet, a table or a column.</summary>
    public bool HidesAnything() => _sheetCodes.Keys.Any(id => !CanReadSheet(id)) || HidesTableOrColumn();

    /// <summary>Tables with a column the profile sees in one period and not in another.</summary>
    /// <param name="shown">The period whose cells are shown.</param>
    /// <param name="other">The period to ask about.</param>
    public IReadOnlyList<int> TablesClosedIn(PeriodKey shown, PeriodKey other)
    {
        var (here, there) = (InPeriod(shown), InPeriod(other));
        return [.. _columnsOfTable.Where(t => t.Value.Exists(c => here.CanReadColumn(c) && !there.CanReadColumn(c))).Select(t => t.Key).Order()];
    }

    /// <summary>Колонки структури, які профіль БАЧИТЬ, — за зростанням (фільтр журналу змін у SQL, R-11).</summary>
    public IReadOnlyList<int> VisibleColumnIds()
        => [.. _tableOfColumn.Keys.Where(CanReadColumn).Order()];

    /// <summary>
    /// Довідники-цілі Lookup цього документа: колонки, які профіль БАЧИТЬ, і поля шапки (шапку бачить кожен, хто бачить документ).
    /// </summary>
    public IReadOnlySet<int> LookupRegistryIds()
    {
        // ✎ P-1201-LIMITS: межі без періоду для ролі, звуженої періодами, порожні — ціль потрібна, якщо колонка видима в її періоді.
        IReadOnlyList<DocumentReadScope> reachable = _period is null
            ? [this, .. _profile.DocumentRolePeriods(_projectId).Select(InPeriod)]
            : [this];
        return _snapshot.Sheets
            .SelectMany(s => s.Tables)
            .SelectMany(t => t.Columns)
            .Where(c => !c.IsDeleted && c.DataType == CellDataType.Lookup && c.LookupRegistryDefId is not null
                        && reachable.Any(s => s.CanReadColumn(c.Id)))
            .Select(c => c.LookupRegistryDefId!.Value)
            .Concat(_snapshot.HeaderFields
                .Where(f => !f.IsDeleted && f.DataType == CellDataType.Lookup && f.LookupRegistryDefId is not null)
                .Select(f => f.LookupRegistryDefId!.Value))
            .ToHashSet();
    }

    /// <summary>Код аркуша знімка; <c>null</c> — аркуша в знімку немає.</summary>
    /// <param name="sheetDefId">Аркуш версії шаблону.</param>
    public string? SheetCodeOf(int sheetDefId) => _sheetCodes.GetValueOrDefault(sheetDefId);

    /// <summary>
    /// Колонки аркуша, які профіль БАЧИТЬ, — за зростанням (журнал аркуша, SQL-фільтр до <c>TOP</c>);
    /// <c>null</c> — аркуша немає в знімку або він закритий цілком.
    /// </summary>
    /// <param name="sheetDefId">Аркуш версії шаблону.</param>
    /// <remarks>
    /// ⛔ Колонки закритих таблиць НЕ входять (<see cref="CanReadColumn"/> їх відсікає), тож їхніх змін немає ні
    /// на сторінці, ні в курсорі. Межі періоду - ті, що задав <see cref="InPeriod"/>.
    /// </remarks>
    public IReadOnlyList<int>? VisibleColumnIdsOfSheet(int sheetDefId)
    {
        if (!_tablesOfSheet.TryGetValue(sheetDefId, out var tables) || !CanReadSheet(sheetDefId))
        {
            return null;
        }

        return [.. tables.SelectMany(t => _columnsOfTable[t]).Where(CanReadColumn).Order()];
    }

    /// <summary>
    /// Таблиці аркуша, які профіль БАЧИТЬ (<c>tableDefId → код</c>), і сховані колонки цих таблиць; <c>null</c> —
    /// аркуша немає в знімку або він закритий цілком (маркер змін аркуша, живе оновлення сітки).
    /// </summary>
    /// <param name="sheetDefId">Аркуш версії шаблону.</param>
    /// <remarks>⛔ Схована таблиця сюди не потрапляє ні кодом, ні ідентифікатором. Межі періоду — ті, що задав <see cref="InPeriod"/>.</remarks>
    public (IReadOnlyDictionary<int, string> Tables, IReadOnlyList<int> HiddenColumnIds)? VisibleTablesOfSheet(int sheetDefId)
    {
        if (!_tablesOfSheet.TryGetValue(sheetDefId, out var tables) || !CanReadSheet(sheetDefId))
        {
            return null;
        }

        var visible = tables.Where(CanReadTable).ToDictionary(t => t, t => _tableCodes[t]);
        var hidden = visible.Keys.SelectMany(t => _columnsOfTable[t]).Where(c => !CanReadColumn(c)).Order().ToList();
        return (visible, hidden);
    }

    /// <summary>
    /// Таблиці аркуша, які профіль БАЧИТЬ (<see cref="CanReadTable"/>), — за зростанням (журнал рядків аркуша, SQL-фільтр
    /// до <c>TOP</c>); <c>null</c> — аркуша немає в знімку або він закритий цілком.
    /// </summary>
    /// <param name="sheetDefId">Аркуш версії шаблону.</param>
    public IReadOnlyList<int>? VisibleTableIdsOfSheet(int sheetDefId)
    {
        if (!_tablesOfSheet.TryGetValue(sheetDefId, out var tables) || !CanReadSheet(sheetDefId))
        {
            return null;
        }

        return [.. tables.Where(CanReadTable).Order()];
    }

    /// <summary>Чи бачить профіль таблицю, якій належить колонка.</summary>
    /// <param name="columnDefId">Колонка версії шаблону.</param>
    /// <remarks>
    /// Для шляхів, що знають лише колонку комірки (зріз подання), а питають про
    /// рядок: рядок належить таблиці, а його ключ — її метадані.
    /// </remarks>
    public bool CanReadTableOf(int columnDefId)
        => TableOf(columnDefId) is { } tableDefId && CanReadTable(tableDefId);

    /// <summary>The table of a column of any version these limits are over; <c>null</c> - none of them has it.</summary>
    /// <param name="columnDefId">Column.</param>
    public int? TableOf(int columnDefId) => _tableOfColumn.TryGetValue(columnDefId, out var tableDefId) ? tableDefId : null;
}
