import type { DocumentTableDto } from '@/api/types';
import type { SourceIssue } from '@/features/calculationIssues/api';
import { copyFieldsOf } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { localized } from '@/shared/i18n/localized';
import { representedFormulaCells, type UnmatchedRows } from './useUnmatchedRows';
import { groupRowCount, groupUnmatchedRows } from './unmatchedRowsModel';

/**
 * ✎ B78 (людина 13.11: «не юзер френдлі, багато тексту»): ПРИЧИНА проблеми розрахунку — один рядок панелі замість
 * переліку комірок.
 *
 * - `sourceDocument` — формула читає документ шаблону-джерела (сервер назвав `sourceTemplateCode`), а значення немає: дія
 *   «Відкрити HSE400» веде до документа САМЕ цього шаблону (✎ no-hardcode PR11, огляд L #1286);
 * - `formula` — інша власна помилка формули, згрупована за кодом і довідником формули (або колонкою);
 * - `blocked` — «не оновлено» через помилку, корінь якої в переліку не показано (інший період, закрите джерело);
 * - `unmatched` / `rejected` / `missingInputs` — рядки, не взяті в розрахунок (колишній банер «Some rows…»);
 * - B66: `stepError` — крок методики рядка впав (`#VALUE`, `#ARG`…); `inactive` — рядки, відсіяні фільтром активності
 *   (D-425), лише кількістю.
 * - ✎ B80 N4: `sourceNotApproved` / `sourceChanged` / `sourceOther` — місяці джерела HSE400 (`sourceIssues`): не
 *   затверджено, змінено після затвердження цього місяця, інший (невідомий клієнту) вид.
 * - ✎ hse400-direct-ref AC-4 (P-1130-HSE400-NOSRC): `sourceProjectMissing` — Land читає HSE400 напряму (`DOCVALUE`), а в
 *   його проєкті HSE400 за рік немає (`SourceProjectMissing`): даних немає,
 *   подання заблоковано.
 * - ✎ land-gas-silent-zero: `sourceEmptyMonth` — у HSE400 за місяць введено самі нулі (складу газу немає), а рядки
 *   пораховано на ньому (`SourceMonthEmpty`); подання не блокує, рядки — у `cells`.
 * - ✎ fx-source-stream-ambiguous-text: `sourceAmbiguous` — місяць джерела без складу, а формула рядка обирає таблицю
 *   джерела умовою, з якої потік однозначно не виводиться (`SourceStreamAmbiguous`): причина — у формулі/методології, не в
 *   документі-джерелі; подання не блокує, рядки — у `cells`.
 */
export type IssueCauseKind =
  | 'sourceProjectMissing'
  | 'sourceEmptyMonth'
  | 'sourceAmbiguous'
  | 'sourceNotApproved'
  | 'sourceChanged'
  | 'sourceOther'
  | 'sourceDocument'
  | 'formula'
  | 'blocked'
  | 'unmatched'
  | 'rejected'
  | 'missingInputs'
  | 'stepError'
  | 'inactive';

/** Куди веде «Показати клітинки/рядки»: перша комірка причини в сітці. */
export interface IssueTarget {
  readonly tableInstanceId: number;
  readonly rowKey: string;
  readonly columnCode: string | null;
}

/**
 * ✎ B80 N4: документ-джерело причини `source*`. Читач не може відкрити джерело — `documentId`, `label` і
 * `sourceApprovedAt` порожні (сервер їх не віддає): ні назви, ні посилання, ні дати джерела.
 */
export interface IssueSource {
  readonly documentId: number | null;
  /** Перший (найраніший) місяць джерела `yyyyMM` — куди веде «Відкрити HSE400». */
  readonly periodKey: number;
  /** «<код проєкту> · <ключ документа>». */
  readonly label: string | null;
  /** Дати першого місяця: коли затверджено джерело і коли — місяць споживача (UTC). */
  readonly sourceApprovedAt: string | null;
  readonly approvedAt: string | null;
  /**
   * ✎ F5-R (D-570): зв'язка `Any` — коли (найпізніше в групі) змінено дані місяця джерела після затвердження цього місяця;
   * `null` — причина `ApprovedOnly` (затвердження джерела) чи не `sourceChanged`.
   */
  readonly sourceChangedAt: string | null;
}

/**
 * ✎ D-584 (людина 28.11): комірка/рядок причини — для розгортання пункту Issues до рядків («56 rows» → перелік) і переходу
 * саме туди. `columnCode` `null` — рядок цілком.
 */
export interface IssueCauseCell {
  readonly tableInstanceId: number;
  readonly rowKey: string;
  readonly rowNumber: number | null;
  readonly columnCode: string | null;
}

/** Рядок панелі — одна причина. */
export interface IssueCause {
  readonly key: string;
  readonly kind: IssueCauseKind;
  /**
   * Бейдж: комірки (помилки формул, з не оновленими залежними), рядки (не взяті в розрахунок) або місяці (B80:
   * різні місяці споживача з проблемою джерела).
   */
  readonly count: number;
  /**
   * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-3): скільки з `count` — НЕ оновлені ЗАЛЕЖНІ комірки (не власні помилки):
   * `count − dependent` — власні комірки причини, їх і показує «Show N places». Немає — залежних немає.
   */
  readonly dependent?: number;
  readonly unit: 'cells' | 'rows' | 'months';
  /** Код помилки (`formula`) — для людської причини (`calcErrorCause`). */
  readonly errorCode: string | null;
  /** Значення входів людськими назвами (паливо: «Diesel», не «37») — без повторів, у порядку появи. */
  readonly subjects: readonly string[];
  /** Показники — заголовки колонок з помилкою. */
  readonly indicators: readonly string[];
  /** Таблиці («Аркуш · Таблиця»). */
  readonly tables: readonly string[];
  readonly target: IssueTarget | null;
  /** ✎ B80 N4: лише для `source*`. */
  readonly source?: IssueSource;
  /** ✎ D-584: комірки/рядки причини (без повторів, у порядку появи); `source*` — порожньо, крім `sourceEmptyMonth`. */
  readonly cells?: readonly IssueCauseCell[];
  /**
   * ✎ no-hardcode PR11 (огляд L #1286): `sourceDocument` — код шаблону-джерела, який назвав сервер (`sourceTemplateCode`
   * помилки); «Відкрити джерело» шукає документ САМЕ цього шаблону. Інші причини — `null`/немає.
   */
  readonly sourceTemplateCode?: string | null;
}

/**
 * Формула читає документ шаблону-джерела (склад газу тощо). ✎ no-hardcode-templates PR9d (людина 14.12: «надалі ми не
 * маємо мати хардкоду»): ознаку дає сервер — `sourceTemplateCode` з ребер `DOCVALUE` формули, а не пошук коду шаблону в
 * тексті формули.
 */
export function readsSourceDocument(error: { readonly sourceTemplateCode?: string | null }): boolean {
  return error.sourceTemplateCode !== null && error.sourceTemplateCode !== undefined && error.sourceTemplateCode !== '';
}

/** Перший довідник, з якого формула шукає запис (`REGFIND('КОД', …)`); `null` — немає. */
export function registryOf(formula: string | null | undefined): string | null {
  if (formula === null || formula === undefined) return null;
  const match = /REGFIND\(\s*'([^']+)'/i.exec(formula);

  return match?.[1] ?? null;
}

/**
 * ✎ B78 F13 P2: колонки-довідники, з яких формула бере ПОЛЕ запису (`REGFIELD([Land_TypeFuel], 'NAME')`): лише їхні
 * значення сервер підставляє назвою запису («Diesel»). Текстові колонки-ключі пошуку (`REGFIND('…', [TypeOfStreams])`,
 * «Makat Gas - Макатский газ») — не довідникові, у перелік палива не йдуть.
 */
export function lookupColumnsOf(formula: string | null | undefined): ReadonlySet<string> {
  const columns = new Set<string>();
  if (formula === null || formula === undefined) return columns;
  for (const match of formula.matchAll(/REGFIELD\(\s*\[([^\]]+)\]\s*,/gi)) {
    if (match[1] !== undefined) columns.add(match[1].trim().toLowerCase());
  }

  return columns;
}

/** Значення входу — назва запису довідника (не Id, який сервер не зміг назвати). */
function isLookupName(value: string | null | undefined): value is string {
  return value !== null && value !== undefined && value.trim() !== '' && !/^\d+$/.test(value.trim());
}

function tableKey(tableCode: string, copy: number | null): string {
  return copy === null ? tableCode : `${tableCode}#${String(copy)}`;
}

function tableIndex(tables: readonly DocumentTableDto[]): Map<string, DocumentTableDto> {
  const index = new Map<string, DocumentTableDto>();
  for (const table of tables) index.set(tableKey(table.tableCode, copyFieldsOf(table).sheetCopyId), table);

  return index;
}

function tableTitle(table: DocumentTableDto | undefined, fallback: string): string {
  if (table === undefined) return fallback;
  const name = localized(table.tableNameL10n) || table.tableCode;
  const sheet = localized(table.sheetNameL10n) || table.sheetCode;

  return sheet.length > 0 ? `${sheet} · ${name}` : name;
}

interface Building {
  key: string;
  kind: IssueCauseKind;
  count: number;
  dependent: number;
  unit: 'cells' | 'rows';
  errorCode: string | null;
  subjects: Set<string>;
  indicators: Set<string>;
  tables: Set<string>;
  target: IssueTarget | null;
  cells: Map<string, IssueCauseCell>;
  sourceTemplateCode: string | null;
}

function addCell(cause: Building, cell: IssueCauseCell): void {
  const key = `${String(cell.tableInstanceId)}\u0000${cell.rowKey}\u0000${cell.columnCode ?? ''}`;
  if (!cause.cells.has(key)) cause.cells.set(key, cell);
}

function freeze(cause: Building): IssueCause {
  return {
    key: cause.key,
    kind: cause.kind,
    count: cause.count,
    dependent: cause.dependent,
    unit: cause.unit,
    errorCode: cause.errorCode,
    subjects: [...cause.subjects],
    indicators: [...cause.indicators],
    tables: [...cause.tables],
    target: cause.target,
    cells: [...cause.cells.values()],
    ...(cause.sourceTemplateCode === null ? {} : { sourceTemplateCode: cause.sourceTemplateCode }),
  };
}

/**
 * Причини панелі: спершу помилки формул (блокують подання), далі рядки поза розрахунком.
 *
 * ⚠ Лічильник помилок — КОМІРКИ: власна помилка (1) + її не оновлені залежні (`dependentCount`); запис «не оновлено»
 * з прихованим коренем — `dependentCount` комірок. Лічильник рядків — рядки груп `groupUnmatchedRows`.
 */
export function buildIssueCauses(rows: UnmatchedRows, tables: readonly DocumentTableDto[]): IssueCause[] {
  const index = tableIndex(tables);
  const causes = new Map<string, Building>();

  const causeOf = (key: string, kind: IssueCauseKind, unit: 'cells' | 'rows', errorCode: string | null): Building => {
    let cause = causes.get(key);
    if (cause === undefined) {
      cause = {
        key,
        kind,
        count: 0,
        dependent: 0,
        unit,
        errorCode,
        subjects: new Set(),
        indicators: new Set(),
        tables: new Set(),
        target: null,
        cells: new Map(),
        sourceTemplateCode: null,
      };
      causes.set(key, cause);
    }

    return cause;
  };

  for (const error of rows.formulaErrors) {
    const table = index.get(tableKey(error.tableCode, error.sheetCopyId ?? null));
    let cause: Building;
    if (error.kind !== 'Error') {
      cause = causeOf('blocked', 'blocked', 'cells', null);
      cause.count += Math.max(1, error.dependentCount);
      cause.dependent += Math.max(1, error.dependentCount) - 1;
    } else if (readsSourceDocument(error)) {
      // ✎ огляд L #1286: причина на кожен шаблон-джерело (код — з сервера), а не одна «hse400» на всі.
      const sourceTemplateCode = error.sourceTemplateCode ?? '';
      cause = causeOf(`sourceDocument:${sourceTemplateCode}`, 'sourceDocument', 'cells', error.errorCode);
      cause.sourceTemplateCode = sourceTemplateCode;
      cause.count += 1 + error.dependentCount;
      cause.dependent += error.dependentCount;
    } else {
      const scope = registryOf(error.formula) ?? error.columnCode;
      cause = causeOf(`formula:${error.errorCode}:${scope}`, 'formula', 'cells', error.errorCode);
      cause.count += 1 + error.dependentCount;
      cause.dependent += error.dependentCount;
    }

    if (error.kind === 'Error') {
      // ✎ B78 F13 P2: «паливо» — лише входи з довідникових колонок формули, назвою запису; текстові входи пошуку
      // (Stream / TypeOfFuel / TypeOfStreams) не рахуються й не показуються.
      const lookups = lookupColumnsOf(error.formula);
      for (const input of error.inputs ?? []) {
        if (lookups.has(input.columnCode.toLowerCase()) && isLookupName(input.value)) cause.subjects.add(input.value);
      }
    }
    cause.indicators.add(localized(error.columnHeaderL10n) || error.columnCode);
    cause.tables.add(tableTitle(table, error.tableCode));
    if (cause.target === null && table !== undefined) {
      cause.target = { tableInstanceId: table.tableInstanceId, rowKey: error.rowKey, columnCode: error.columnCode };
    }
    if (table !== undefined) {
      addCell(cause, { tableInstanceId: table.tableInstanceId, rowKey: error.rowKey, rowNumber: error.rowNumber, columnCode: error.columnCode });
    }
  }

  for (const group of groupUnmatchedRows(rows.issues, tables, rows.hints)) {
    const kind: IssueCauseKind = group.inactive
      ? 'inactive'
      : group.stepError
        ? 'stepError'
        : group.missingInputs
          ? 'missingInputs'
          : group.rejected
            ? 'rejected'
            : 'unmatched';
    const cause = causeOf(`rows:${kind}`, kind, 'rows', null);
    cause.count += groupRowCount(group);
    cause.tables.add(group.sheetName.length > 0 ? `${group.sheetName} · ${group.tableName}` : group.tableName);
    const first = group.rows[0];
    if (group.tableInstanceId !== null && !group.inactive) {
      for (const row of group.rows) {
        // ✎ D-584: що саме заповнити — назви колонок, яких бракує (для «чому» пункту Issues).
        for (const column of row.missingColumns) if (column.column) cause.indicators.add(column.name);
        addCell(cause, {
          tableInstanceId: group.tableInstanceId,
          rowKey: row.rowKey,
          rowNumber: row.rowNumber,
          columnCode: row.missingColumns.find((column) => column.column)?.code ?? null,
        });
      }
    }
    if (cause.target === null && group.tableInstanceId !== null && first !== undefined) {
      cause.target = {
        tableInstanceId: group.tableInstanceId,
        rowKey: first.rowKey,
        columnCode: first.missingColumns.find((column) => column.column)?.code ?? null,
      };
    }
  }

  // ✎ B80 N4: причини джерела — ПЕРШИМИ: вони пояснюють причину `sourceDocument` (складу газу немає, бо місяць не затверджено).
  const order: Record<IssueCauseKind, number> = {
    sourceProjectMissing: -1,
    sourceNotApproved: 0,
    sourceChanged: 1,
    sourceEmptyMonth: 2,
    sourceAmbiguous: 3,
    sourceOther: 4,
    sourceDocument: 5,
    formula: 6,
    blocked: 7,
    stepError: 8,
    missingInputs: 9,
    rejected: 10,
    unmatched: 11,
    inactive: 12,
  };

  return [...sourceCauses(rows.sourceIssues ?? [], index), ...[...causes.values()].map(freeze)].sort(
    (a, b) => order[a.kind] - order[b.kind],
  );
}

/** Вид причини за `SourceIssueDto.kind`; невідомий вид — загальна причина джерела (новий вид сервера не ламає панель). */
export function sourceKindOf(kind: string): IssueCauseKind {
  if (kind === 'SourceProjectMissing') return 'sourceProjectMissing';
  if (kind === 'SourceMonthNotApproved') return 'sourceNotApproved';
  if (kind === 'SourceChangedAfterApproval') return 'sourceChanged';
  if (kind === 'SourceMonthEmpty') return 'sourceEmptyMonth';
  if (kind === 'SourceStreamAmbiguous') return 'sourceAmbiguous';

  return 'sourceOther';
}

/**
 * ✎ B80 N4: причини джерела — одна на (вид, документ-джерело); лічильник — РІЗНІ місяці споживача (`monthNumber`),
 * назви — місяці джерела за зростанням. Недоступне читачеві джерело (усі поля джерела `null`) — окрема причина без
 * назви, посилання й дати джерела.
 */
function sourceCauses(issues: readonly SourceIssue[], index: ReadonlyMap<string, DocumentTableDto>): IssueCause[] {
  const groups = new Map<string, SourceIssue[]>();
  for (const issue of issues) {
    // ✎ F5-R: «дані джерела змінено» (Any, `sourceChangedAt`) — окрема причина від «затвердження джерела змінилось».
    const variant = (issue.sourceChangedAt ?? null) === null ? '' : ':data';
    const key = `source:${sourceKindOf(issue.kind)}${variant}:${String(issue.sourceDocumentId ?? 'hidden')}`;
    groups.set(key, [...(groups.get(key) ?? []), issue]);
  }

  return [...groups].map(([key, group]) => {
    const sorted = [...group].sort((a, b) => a.sourcePeriodKey - b.sourcePeriodKey);
    const first = sorted[0]!;
    const visible = first.sourceDocumentId !== null;
    const cells = sourceRowCells(sorted, index);
    const label =
      visible && first.sourceDocumentKey !== null
        ? [first.sourceProjectCode, first.sourceDocumentKey].filter((part) => part !== null && part !== '').join(' · ')
        : null;

    return {
      key,
      kind: sourceKindOf(first.kind),
      count: new Set(group.map((issue) => issue.monthNumber)).size,
      unit: 'months',
      errorCode: null,
      subjects: [...new Set(sorted.map((issue) => formatPeriodKey(issue.sourcePeriodKey) || String(issue.sourcePeriodKey)))],
      indicators: [],
      tables: [...new Set(cells.map(({ table }) => tableTitle(table, table.tableCode)))],
      target: cells[0] === undefined ? null : { tableInstanceId: cells[0].table.tableInstanceId, rowKey: cells[0].rowKey, columnCode: null },
      cells: cells.map(({ table, rowKey }) => ({ tableInstanceId: table.tableInstanceId, rowKey, rowNumber: null, columnCode: null })),
      source: {
        documentId: visible ? first.sourceDocumentId : null,
        periodKey: first.sourcePeriodKey,
        label,
        sourceApprovedAt: visible ? first.sourceApprovedAt : null,
        approvedAt: first.approvedAt,
        sourceChangedAt: latestChange(group),
      },
    };
  });
}

/** ✎ land-gas-silent-zero: рядки `SourceMonthEmpty` у таблицях сторінки — без повторів (рядок кількох місяців — один). */
function sourceRowCells(
  issues: readonly SourceIssue[],
  index: ReadonlyMap<string, DocumentTableDto>,
): { readonly table: DocumentTableDto; readonly rowKey: string }[] {
  const cells = new Map<string, { table: DocumentTableDto; rowKey: string }>();
  for (const issue of issues) {
    for (const row of issue.rows ?? []) {
      const table = index.get(tableKey(row.tableCode, row.sheetCopyId ?? null));
      if (table !== undefined) cells.set(`${String(table.tableInstanceId)}|${row.rowKey}`, { table, rowKey: row.rowKey });
    }
  }

  return [...cells.values()];
}

/** ✎ F5-R (D-570): найпізніша зміна даних джерела серед рядків групи (ISO UTC однакової форми — порівняння рядків). */
function latestChange(group: readonly SourceIssue[]): string | null {
  let latest: string | null = null;
  for (const issue of group) {
    const at = issue.sourceChangedAt ?? null;
    if (at !== null && (latest === null || Date.parse(at) > Date.parse(latest))) latest = at;
  }

  return latest;
}

/**
 * ✎ B78 F13 P3-3: сервер віддає не більше `CalculationIssuesDto.MaxFormulaErrors` записів, а `formulaErrorTotal` —
 * УСІ видимі комірки. Записи покривають комірки так: власна помилка — 1 + її не оновлені залежні, «не оновлено» з
 * прихованим коренем — `dependentCount`. Без стелі сума дорівнює `formulaErrorTotal`; менша — частину записів відкинуто,
 * і лічильники причин — нижня межа («N+»).
 */
export function formulaErrorsTruncated(rows: UnmatchedRows): boolean {
  // ✎ Огляд M4 (2): документ «рік» — обрізання визначено за відповіддю року (`splitIssuesByMonth`), не за місяцем.
  if (rows.truncatedFormulaErrors === true) return true;

  return (rows.formulaErrorTotal ?? 0) > representedFormulaCells(rows.formulaErrors);
}

/** Перші `limit` назв через кому і «…», якщо є ще. */
export function namesOf(names: readonly string[], limit = 3): string {
  const shown = names.slice(0, limit).join(', ');

  return names.length > limit ? `${shown}…` : shown;
}
