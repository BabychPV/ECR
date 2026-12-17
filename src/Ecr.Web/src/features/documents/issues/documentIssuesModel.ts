import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import type { NeedsInputTable } from '@/features/grid/needsInputState';
import { needsInputHint } from '@/features/grid/needsInput';
import type { TableAttention } from '@/features/grid/rowAttentionStore';
import { atLineStart, rowKeyText } from '@/features/grid/rowKeyText';
import { calcErrorCause } from '@/features/grid/calcError';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { ruleLabel } from '../ruleLabel';
import { buildIssueCauses, formulaErrorsTruncated, namesOf, type IssueCause, type IssueCauseKind } from '../calculationIssuesPanelModel';
import { groupBySheet } from '../sheetCopies/sheetGroups';
import { copyFieldsOf, sheetTabKey } from '../sheetCopies/sheetCopyTypes';
import type { MonthUnmatchedRows, UnmatchedRows } from '../useUnmatchedRows';
import { isHeaderFinding } from '../inspector/headerFinding';
import { gateOf, isStaleResults, SubmitBlockedRule, type GateKind } from './documentIssueGates';
import { isLockedMissingInput, lockedMonthKey } from '@/features/calculationIssues/lockedMonths';
import { isPersonFacingIssue } from '@/features/calculationIssues/personFacing';
import type { CalculationIssue } from '@/features/calculationIssues/api';

/**
 * ✎ D-584 (людина 28.11: «система має ДОПОМАГАТИ, а не засипати інформацією»): ОДНЕ поняття «проблема документа» —
 * те, що людина мусить виправити в ЦЬОМУ документі, — і одна модель для кнопки над сіткою, бейджа вкладки Issues і
 * переліку в ній. Доти кнопка рахувала лише зауваження перевірки, а проблеми розрахунку й порожні обов'язкові комірки
 * жили в окремих таблицях (смуга розрахунку, вкладка Status): «у документі проблеми, а Issues каже 0».
 *
 * Джерела (кожне — з живих даних, тож виправлене зникає саме):
 * - зауваження останньої перевірки (сервер, увесь документ; після автозбереження сторінка перевіряє тихо ще раз);
 * - порожні обов'язкові комірки змонтованих сіток (`needsInputState`, миттєво під час введення) — вони ЗАМІНЮЮТЬ
 *   зауваження перевірки `ECR-CELL-0422` / `ECR-CALC-0437` своєї таблиці (ті самі комірки, але вже застарілі);
 * - проблеми розрахунку (`calculation-issues`): причини B78 по аркушу, однакові причини місяців — один пункт;
 *   «Помилки формул» перевірки (`FORMULA-ERROR`) не повторюються — це ті самі комірки;
 * - рядки з утраченим посиланням на довідник (сітки).
 *
 * НЕ проблеми: службові повідомлення (збій збереження, конфлікт, відновлення правок, «округлено») — рядок повідомлень;
 * рядки, відсіяні фільтром активності; закриті місяці — довідка окремим розділом, у лічильник не йдуть.
 *
 * Кожен пункт — ланцюжок «ЩО → ДЕ → ЧОМУ → Перейти»: без місця чи причини пункту не буває.
 */

/** Рівень: помилка не дасть подати; попередження — варто виправити. */
export type IssueSeverity = 'error' | 'warning';

/**
 * Розділ переліку (заголовок групи): шапка, ворота подання (`gate` — «приховане», невідомі), джерело, обов'язкові, правила,
 * розрахунок, посилання.
 */
export type IssueKind = 'header' | 'gate' | 'source' | 'required' | 'rule' | 'calc' | 'link';

/** Куди веде «Перейти». */
export type IssueTarget =
  | { readonly type: 'finding'; readonly finding: ValidationFindingDto }
  | { readonly type: 'cell'; readonly tableInstanceId: number; readonly rowKey: string; readonly columnCode: string | null }
  // ✎ no-hardcode PR11 (огляд L #1286): документ шаблону-джерела; `templateCode` — що назвав сервер (`null` — будь-яке джерело документа).
  | { readonly type: 'sourceDocument'; readonly periodKey: number; readonly templateCode: string | null }
  | { readonly type: 'source'; readonly documentId: number; readonly periodKey: number };

/** Один рядок/комірка пункту (розгортання «N rows»). */
export interface IssueEntry {
  readonly key: string;
  /** «Row 3 · Fuel · June 2026». */
  readonly where: string;
  /** Власний текст, коли він відрізняється від заголовка пункту (повідомлення правила рядка). */
  readonly text: string | null;
  readonly target: IssueTarget | null;
  /** Комірку правили після перевірки — «перевіряється знову», у лічильник не йде. */
  readonly pending: boolean;
  /** Зауваження перевірки, з якого пункт (дія «Split <month>» правила `PERMIT-SPLIT`). */
  readonly finding?: ValidationFindingDto;
  /** Адреса для «!» біля підпису рядка (`requestAttentionFocus`). */
  readonly focusKey?: string;
}

export interface IssueItem {
  readonly id: string;
  /** Ключ вкладки аркуша; `null` — документ цілком (шапка, джерело HSE400). */
  readonly sheetKey: string | null;
  readonly sheetName: string;
  /**
   * ✎ integ-issues-source-this-sheet: для пункту рівня документа (`sheetKey === null`, джерело HSE400) — аркуші його відомих
   * зачеплених рядків; порожньо/немає — аркуші невідомі, пункт показується на кожному.
   */
  readonly sheetKeys?: readonly string[];
  readonly kind: IssueKind;
  readonly severity: IssueSeverity;
  /** ЩО не так — простими словами. */
  readonly problem: string;
  /** ДЕ — таблиця, колонка, місяці. */
  readonly where: string;
  /** ЧОМУ / що зробити. */
  readonly why: string | null;
  /** Скільки (без «перевіряється знову»). */
  readonly count: number;
  readonly unit: 'rows' | 'cells' | 'months' | 'issues';
  /** Лічильник — нижня межа (сервер обрізав перелік). */
  readonly atLeast: boolean;
  /**
   * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-3): НЕ оновлені залежні комірки причини розрахунку — окремо від `count`
   * (його рахує «Show N places»); немає/0 — залежних немає.
   */
  readonly dependent?: number;
  readonly entries: readonly IssueEntry[];
  /** Головна дія. */
  readonly target: IssueTarget | null;
  /**
   * `recalculate` (✎ issue-recalc-action): зауваження аркуша без комірки «результати методологій застаріли» — дія не
   * «перейти» (місця немає), а «Перерахувати» (та сама дія, що в рядку дій сторінки); `target` у нього `null`.
   */
  readonly targetLabel: 'goTo' | 'openHse400' | 'recalculate';
  /** Друга дія — показати в сітці (для HSE400 — комірки, що його чекають). */
  readonly secondary: IssueTarget | null;
  /** Технічне (коди правил, формули) — лише в «Details». */
  readonly details: readonly string[];
  /** Місяці розрахунку пункту. */
  readonly calcMonths: readonly number[];
  /**
   * Технічне розрахунку (формули, коди, кроки, дати джерела) — дані панелі B78, ЛИШЕ цієї причини, по місяцях; показ —
   * у «Details» і лише з правом `Calculation.View`.
   */
  readonly technical: readonly MonthUnmatchedRows[];
  /** Вид причини розрахунку (`calc`/`source`); інакше `null`. */
  readonly causeKind: IssueCauseKind | null;
  /** Таблиця шаблону пункту (`null` — кілька таблиць чи рівень документа) — для e2e й фокусу. */
  readonly tableDefId: number | null;
  /** Місяці, яких стосується пункт (документ «рік»); порожньо — період сторінки. */
  readonly periods: readonly number[];
  /** Ключі фокусу «!» (рядки цього пункту). */
  readonly focusKeys: readonly string[];
  readonly order: number;
}

export interface DocumentIssues {
  readonly items: readonly IssueItem[];
  /** Чи є результат перевірки (інакше аркуші поза змонтованими перевірено не повністю). */
  readonly checked: boolean;
  /**
   * ✎ integ-issues-freshness AC-0/AC-3: чи свіжі проблеми розрахунку — `pending` (перерахунок іде або чекає після правки:
   * «Recalculating… issues will update»), `stale` (результати застарілі, перерахунку не чекаємо: «may be outdated»),
   * `null`/немає — актуальні або невідомо.
   */
  readonly calcState?: CalcFreshness;
  /**
   * ✎ fx-issues-counters-1215: ключі вкладок аркушів, чий місяць сторінки ПОДАНО чи ЗАТВЕРДЖЕНО: їхні порожні входи не
   * рахуються (рішення людини 02.12), і порожній «This sheet» каже саме це. Немає — невідомо/немає.
   */
  readonly lockedSheets?: ReadonlySet<string>;
}

/** Свіжість проблем розрахунку в Issues. */
export type CalcFreshness = 'pending' | 'stale' | null;

/**
 * Свіжість за станом розрахунку (`calc-status`): задача в черзі/рахується — `pending`; результати застарілі й є збережені
 * після прогону комірки (тихий автоперерахунок Q2 уже на підході) — `pending`; застарілі без них — `stale`.
 */
export function calcFreshnessOf(
  status: { readonly activeJobs: readonly unknown[]; readonly resultsStale?: boolean | null; readonly staleMonths?: readonly { readonly recalculable: boolean }[] } | undefined,
  savedSinceRun: number,
): CalcFreshness {
  if (status === undefined) return null;
  if (status.activeJobs.length > 0) return 'pending';
  const stale = status.resultsStale === true || (status.staleMonths ?? []).some((month) => month.recalculable);
  if (!stale) return null;

  return savedSinceRun > 0 ? 'pending' : 'stale';
}

/** Як назвати рядок і колонку (сторінка знає зрізи в кеші). */
export interface IssueNames {
  readonly rowName: (tableInstanceId: number, rowKey: string, rowNumber: number | null) => string;
  readonly columnName: (tableInstanceId: number, columnCode: string) => string;
}

/** Правлені після перевірки комірки: `"{tableDefId}|{rowKey}|{columnCode}"` і рядки `"{tableDefId}|{rowKey}|*"`. */
export type EditedCells = ReadonlySet<string>;

export const editedCellKey = (tableDefId: number, rowKey: string, columnCode: string | null): string =>
  `${String(tableDefId)}|${rowKey}|${columnCode ?? '*'}`;

export interface IssueSources {
  readonly tables: readonly DocumentTableDto[];
  readonly periodKey: number;
  readonly yearLayout: boolean;
  /** Зауваження перевірки; `null` — не перевіряли. */
  readonly messages: readonly ValidationFindingDto[] | null;
  /** Проблеми розрахунку: місяці (оригінали й кожна копія — окремим записом). */
  readonly calc: readonly MonthUnmatchedRows[];
  readonly needsInput: readonly NeedsInputTable[];
  readonly attention: readonly TableAttention[];
  readonly edited: EditedCells;
  readonly names: IssueNames;
  /**
   * ✎ integ-issues-freshness AC-0: комірки, збережені після прогону, з якого переліки розрахунку (`calcSavedCellKey`).
   * «Missing input» такої комірки, якщо вона вже НЕ порожня в сітці, — не показується до кінця перерахунку. Не задано — нічого.
   */
  readonly calcSaved?: ReadonlySet<string>;
  /**
   * ✎ integ-required-inputs-submit-gap AC-3 (людина 02.12): місяці, заблоковані робочим процесом (подано / затверджено), —
   * `lockedMonthKey(tableDefId, periodKey)`. «Missing input» такого місяця не показується й не рахується (збережені проблеми
   * не видаляються); повернення місяця в чернетку повертає їх. Не задано — нічого.
   */
  readonly lockedMonths?: ReadonlySet<string>;
  /**
   * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-4): свіжість проблем розрахунку (`calcFreshnessOf`). `pending` — перерахунок
   * іде чи чекає після правки: «результати застаріли» з ручним «Перерахувати» тоді не показується (його лікує сам
   * перерахунок), а ворота «іде перерахунок» не пункт, а саме це `pending`. Не задано — як `null`.
   */
  readonly calcState?: CalcFreshness;
}

/** Правила перевірки, які замінює живий перелік обов'язкових комірок змонтованої таблиці. */
export const RequiredRules: ReadonlySet<string> = new Set(['ECR-CELL-0422', 'ECR-CALC-0437']);
/** Помилки формул у результаті перевірки — ті самі комірки, що й у проблемах розрахунку. */
export const FormulaErrorRule = 'FORMULA-ERROR';

/** Порядок розділів: документ, потім (у межах аркуша) обов'язкові, правила, розрахунок, посилання. */
const KindOrder: Readonly<Record<IssueKind, number>> = { header: 0, gate: 1, source: 2, required: 3, rule: 4, calc: 5, link: 6 };

/**
 * Проблеми розрахунку, що НЕ є проблемою людини (довідка), — ОДНЕ правило з бейджем таблиці навігатора
 * (✎ integ-issues-freshness AC-2; пакет C змінює його лише в `personFacing.ts`).
 */
export { isPersonFacingIssue };

/**
 * ✎ integ-issues-freshness AC-0/AC-1(а): комірка, збережена ПІСЛЯ показаного прогону розрахунку (`savedEdits`,
 * `calcSavedCellKey`), — `"{екземпляр}|{рядок}|{колонка}"`.
 */
export const calcSavedCellKey = (tableInstanceId: number, rowKey: string, columnCode: string): string =>
  `${String(tableInstanceId)}|${rowKey}|${columnCode}`;

const NoLockedMonths: ReadonlySet<string> = new Set<string>();

function lockedMonthsOf(sources: Pick<IssueSources, 'lockedMonths'>): ReadonlySet<string> {
  return sources.lockedMonths ?? NoLockedMonths;
}

interface SheetInfo {
  readonly key: string;
  readonly name: string;
  readonly ordinal: number;
}

function tableKey(tableCode: string, copy: number | null): string {
  return copy === null ? tableCode : `${tableCode}#${String(copy)}`;
}

function tableName(table: DocumentTableDto): string {
  return localized(table.tableNameL10n) || table.tableCode;
}

function monthLabel(periodKey: number): string {
  return formatPeriodKey(periodKey) || String(periodKey);
}

/** «June 2026», «June, July 2026» — місяці причини. */
function monthsLabel(months: readonly number[]): string {
  return namesOf([...new Set(months)].sort((a, b) => a - b).map(monthLabel), 4);
}

function joinWhere(parts: readonly (string | null | undefined)[]): string {
  return parts.filter((part): part is string => typeof part === 'string' && part.length > 0).join(' · ');
}

/**
 * Модель переліку: пункти, згруповані за аркушем і розділом, однакові причини — один пункт з «N rows».
 * ⛔ БЕЗПЕКА (P1): пункти лише з таблиць, які сервер віддав у структурі (`tables`), — як і раніше в Issues.
 */
export function buildDocumentIssues(sources: IssueSources): DocumentIssues {
  const { tables, names } = sources;
  const sheets = new Map<string, SheetInfo>();
  for (const group of groupBySheet([...tables])) sheets.set(group.key, { key: group.key, name: group.name, ordinal: group.ordinal * 1000 + group.copyOrdinal });
  const sheetOfTable = (table: DocumentTableDto): SheetInfo => {
    const key = sheetTabKey(table.sheetCode, copyFieldsOf(table).sheetCopyId);
    return sheets.get(key) ?? { key, name: localized(table.sheetNameL10n) || table.sheetCode, ordinal: table.sheetOrdinal * 1000 };
  };
  const byInstance = new Map(tables.map((table) => [table.tableInstanceId, table]));
  // Знахідка перевірки адресує таблицю шаблону: оригінал (перевірка — по оригіналах).
  const byDef = new Map<number, DocumentTableDto>();
  for (const table of tables) {
    const known = byDef.get(table.tableDefId);
    if (known === undefined || ((known.sheetCopyId ?? null) !== null && (table.sheetCopyId ?? null) === null)) byDef.set(table.tableDefId, table);
  }

  const items: IssueItem[] = [];
  const order = (sheet: SheetInfo | null, kind: IssueKind, severity: IssueSeverity, table?: DocumentTableDto): number =>
    (sheet === null ? 0 : 1 + sheet.ordinal) * 1e6 + KindOrder[kind] * 1e5 + (severity === 'error' ? 0 : 5e4) + (table?.tableOrdinal ?? 0);

  /*
   * ✎ D-584 (живий прохід 28.11: ті самі 17 рядків — і «Status is empty», і «не взято в розрахунок»): одна причина — один
   * пункт. Рядок, у якому є відкрита обов'язкова комірка (ця таблиця, цей місяць або колонка без місяця), — його
   * «не розраховано / правило не підійшло» розрахунку є НАСЛІДКОМ: окремо не перелічується й не рахується, а пункт
   * обов'язкового значення каже, що рядок без нього не розраховується. Ключ — `"{екземпляр}|{рядок}|{місяць|*}"`.
   */
  const requiredRows = new Set<string>();
  const requiredRowKey = (tableInstanceId: number, rowKey: string, month: number | null): string =>
    `${String(tableInstanceId)}|${rowKey}|${month === null ? '*' : String(month)}`;
  const absorbedRows = new Set<string>();
  /** Пункти обов'язкових колонок ШАБЛОНУ: їхнє «чому» не каже про розрахунок — допишемо, якщо рядки не розраховано. */
  const templateRequired = new Set<string>();

  // ── 1. Порожні обов'язкові комірки змонтованих сіток (живі) ────────────────────────────────────────────────
  const liveRequired = new Set<number>();
  for (const live of sources.needsInput) {
    if (live.periodKey !== sources.periodKey) continue;
    const table = byInstance.get(live.tableInstanceId);
    if (table === undefined) continue;
    liveRequired.add(table.tableDefId);
    const sheet = sheetOfTable(table);
    const groups = new Map<string, { column: string; level: 'block' | 'warn'; why: string; cells: typeof live.cells[number][] }>();
    for (const cell of live.cells) {
      // «Missing input» з переліку розрахунку — це пункт розрахунку нижче, а не другий раз тут.
      if (cell.source === 'calcIssue') continue;
      requiredRows.add(requiredRowKey(table.tableInstanceId, cell.rowKey, sources.yearLayout ? (cell.ownerPeriodKey ?? null) : null));
      const id = `${cell.columnCode}|${cell.level}`;
      const group = groups.get(id) ?? { column: cell.columnCode, level: cell.level, why: needsInputHint(cell), cells: [] };
      group.cells.push(cell);
      groups.set(id, group);
    }
    for (const [id, group] of groups) {
      const column = names.columnName(table.tableInstanceId, group.column);
      const severity: IssueSeverity = group.level === 'block' ? 'error' : 'warning';
      const entries = group.cells.map((cell): IssueEntry => ({
        key: `${String(table.tableInstanceId)}:${cell.rowKey}:${cell.columnCode}`,
        where: joinWhere([
          atLineStart(names.rowName(table.tableInstanceId, cell.rowKey, null)),
          sources.yearLayout && cell.ownerPeriodKey != null ? monthLabel(cell.ownerPeriodKey) : null,
        ]),
        text: null,
        target: { type: 'cell', tableInstanceId: table.tableInstanceId, rowKey: cell.rowKey, columnCode: cell.columnCode },
        pending: false,
      }));
      if (group.cells.some((cell) => cell.source === 'template')) templateRequired.add(`required:${String(table.tableInstanceId)}:${id}`);
      items.push({
        id: `required:${String(table.tableInstanceId)}:${id}`,
        sheetKey: sheet.key,
        sheetName: sheet.name,
        kind: 'required',
        severity,
        problem: t('inspector.issues.required.problem', { column }),
        where: joinWhere([tableName(table), column]),
        why: group.why,
        count: entries.length,
        unit: 'cells',
        atLeast: false,
        entries,
        target: entries[0]?.target ?? null,
        targetLabel: 'goTo',
        secondary: null,
        details: [],
        calcMonths: [],
        technical: [],
        causeKind: null,
        tableDefId: table.tableDefId,
        periods: sources.yearLayout ? uniqueSorted(group.cells.map((cell) => cell.ownerPeriodKey ?? null)) : [],
        focusKeys: [],
        order: order(sheet, 'required', severity, table),
      });
    }
  }

  // ── 2. Зауваження перевірки ──────────────────────────────────────────────────────────────────────────────
  const findingGroups = new Map<string, { table: DocumentTableDto | null; findings: ValidationFindingDto[] }>();
  // ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-0/1): ворота подання рівня документа — свій вид (за `messageKey`); пункт
  // будується ПІСЛЯ розрахунку й сіток (розділ 5): ворота відкидаються, коли живий пункт тієї самої причини вже є.
  const gates: { readonly gate: GateKind; readonly finding: ValidationFindingDto }[] = [];
  const calcPending = sources.calcState === 'pending';
  for (const finding of sources.messages ?? []) {
    if (finding.ruleCode === FormulaErrorRule) continue;
    if (finding.tableDefId === 0) {
      const gate = gateOf(finding);
      if (gate !== null && gate !== 'hidden') {
        gates.push({ gate, finding });
        continue;
      }
      if (!isHeaderFinding(finding) && finding.ruleCode !== SubmitBlockedRule) continue;
      const id = `doc|${finding.ruleCode}|${finding.severity}`;
      const group = findingGroups.get(id) ?? { table: null, findings: [] };
      group.findings.push(finding);
      findingGroups.set(id, group);
      continue;
    }
    // ⛔ Таблиці немає серед видимих — зауваження для цієї людини не існує.
    const table = byDef.get(finding.tableDefId);
    if (table === undefined) continue;
    // ✎ P-1204-ISSUES-FINAL (AC-4): іде перерахунок — «результати застаріли» з ручним «Перерахувати» не показується: його лікує
    // сам перерахунок (рядок «Recalculating…» над переліком), а дві суперечливі підказки одночасно збивають.
    if (calcPending && isStaleResults(finding)) continue;
    // Жива модель обов'язкових комірок цієї таблиці вже показує те саме — без застарілої копії.
    if (RequiredRules.has(finding.ruleCode) && finding.rowKey !== null && liveRequired.has(finding.tableDefId)) continue;
    // ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-3): річний вигляд — знахідка місяця, заблокованого робочим процесом
    // (подано / погоджено), не показується й не рахується, як і «Missing input» (`lockedMonths`); збережена знахідка не
    // видаляється — повернення місяця в чернетку повертає її.
    if (sources.yearLayout && finding.periodKey != null && lockedMonthsOf(sources).has(lockedMonthKey(finding.tableDefId, finding.periodKey))) continue;
    const id = `${String(finding.tableDefId)}|${finding.ruleCode}|${finding.columnCode ?? ''}|${finding.severity}`;
    const group = findingGroups.get(id) ?? { table, findings: [] };
    group.findings.push(finding);
    findingGroups.set(id, group);
  }
  for (const [id, group] of findingGroups) {
    const first = group.findings[0]!;
    const severity: IssueSeverity = first.severity === 'Error' ? 'error' : 'warning';
    const table = group.table;
    const header = table === null && isHeaderFinding(first);
    const sheet = table === null ? null : sheetOfTable(table);
    const required = RequiredRules.has(first.ruleCode) && first.columnCode !== null;
    // ✎ issue-recalc-action: відмова подання «результати методологій застаріли» (`ValidateDocumentHandler`) — рівня АРКУША:
    // таблиця — лише перша таблиця аркуша (адреса), рядка й колонки немає; «Go to» нікуди не веде, ліки — перерахунок.
    const staleResults = table !== null && isStaleResults(first);
    // ✎ D-584: заголовок колонки — із самого зауваження (сервер, мовою читача), а не код: пункт не змінює вигляду, коли
    // сітка змонтується й живий перелік обов'язкових комірок замінить зауваження.
    const column =
      table !== null && first.columnCode !== null ? (first.columnHeader ?? names.columnName(table.tableInstanceId, first.columnCode)) : null;
    const problem = required && column !== null ? t('inspector.issues.required.problem', { column }) : first.message;
    const entries = group.findings.map((finding, index): IssueEntry => {
      const rowKey = finding.rowKey;
      const pending =
        table !== null &&
        rowKey !== null &&
        (sources.edited.has(editedCellKey(table.tableDefId, rowKey, finding.columnCode)) ||
          (finding.columnCode === null && sources.edited.has(editedCellKey(table.tableDefId, rowKey, null))));
      const navigable = finding.tableDefId !== 0 || isHeaderFinding(finding);
      if (required && table !== null && rowKey !== null && !pending) {
        requiredRows.add(requiredRowKey(table.tableInstanceId, rowKey, sources.yearLayout ? (finding.periodKey ?? null) : null));
      }

      return {
        key: `${id}#${String(index)}`,
        where: joinWhere([
          table === null || rowKey === null ? null : atLineStart(names.rowName(table.tableInstanceId, rowKey, null)),
          // Колонка — уже в заголовку пункту (пункт — одна колонка).
          sources.yearLayout && finding.periodKey != null ? monthLabel(finding.periodKey) : null,
        ]),
        text: required || finding.message === problem ? null : finding.message,
        target: navigable ? { type: 'finding', finding } : null,
        pending,
        finding,
        ...(rowKey === null || table === null ? {} : { focusKey: `finding:${String(finding.tableDefId)}:${rowKey}` }),
      };
    });
    const counted = entries.filter((entry) => !entry.pending);
    if (required && first.ruleCode === 'ECR-CELL-0422') templateRequired.add(`rule:${id}`);
    items.push({
      id: `rule:${id}`,
      sheetKey: sheet?.key ?? null,
      sheetName: sheet?.name ?? '',
      kind: table === null ? (header ? 'header' : 'gate') : required ? 'required' : 'rule',
      severity,
      problem,
      where: header
        ? t('document.header.title')
        : table === null
          ? ''
          : joinWhere([tableName(table), column, sources.yearLayout ? monthsLabel(periodsOf(group.findings)) : null]),
      why:
        first.ruleCode === SubmitBlockedRule
          ? submitBlockedWhy(staleResults, t)
          : required
            ? requiredWhy(first)
            : severity === 'error'
              ? t('inspector.issues.why.blocksSubmit')
              : t('inspector.issues.why.warning'),
      count: counted.length,
      unit: table === null || first.rowKey === null ? 'issues' : required ? 'cells' : 'rows',
      atLeast: false,
      entries,
      target: staleResults ? null : ((counted[0] ?? entries[0])?.target ?? null),
      targetLabel: staleResults ? 'recalculate' : 'goTo',
      secondary: null,
      details: required ? [] : [t('inspector.issues.ruleCode', { code: first.displayCode ?? ruleLabel(first.ruleCode) })],
      calcMonths: [],
      technical: [],
      causeKind: null,
      tableDefId: table?.tableDefId ?? null,
      periods: sources.yearLayout ? periodsOf(group.findings) : [],
      focusKeys: entries.flatMap((entry) => (entry.focusKey === undefined ? [] : [entry.focusKey])),
      order: order(sheet, table === null ? (header ? 'header' : 'gate') : required ? 'required' : 'rule', severity, table ?? undefined),
    });
  }

  // ── 3. Проблеми розрахунку ───────────────────────────────────────────────────────────────────────────────
  interface CalcAcc {
    sheet: SheetInfo | null;
    cause: IssueCause;
    count: number;
    dependent: number;
    months: number[];
    cells: Map<string, { cell: NonNullable<IssueCause['cells']>[number]; month: number }>;
    subjects: Set<string>;
    indicators: Set<string>;
    /** ✎ fx-doc-workflow-ux AC-3 (A-08): допустимі коди рядків (комбінації з підказок таблиць) для причини «правило не знайдено». */
    allowed: Set<string>;
    tables: Set<string>;
    firstTable: DocumentTableDto | undefined;
    atLeast: boolean;
    technical: MonthUnmatchedRows[];
  }
  const calc = new Map<string, CalcAcc>();
  const accumulate = (
    sheet: SheetInfo | null,
    cause: IssueCause,
    month: number,
    firstTable: DocumentTableDto | undefined,
    technical: UnmatchedRows,
    atLeast = false,
  ): void => {
    const id = `${sheet?.key ?? 'doc'}|${cause.key}`;
    const known = calc.get(id);
    const acc: CalcAcc = known ?? {
      sheet,
      cause,
      count: 0,
      dependent: 0,
      months: [],
      cells: new Map(),
      subjects: new Set(),
      indicators: new Set(),
      allowed: new Set(),
      tables: new Set(),
      firstTable,
      atLeast: false,
      technical: [],
    };
    acc.technical.push({ periodKey: month, rows: technical });
    acc.atLeast ||= atLeast;
    acc.count += cause.count;
    acc.dependent += cause.dependent ?? 0;
    acc.months.push(month);
    for (const cell of cause.cells ?? []) {
      const key = `${String(month)}|${String(cell.tableInstanceId)}|${cell.rowKey}|${cell.columnCode ?? ''}`;
      if (!acc.cells.has(key)) acc.cells.set(key, { cell, month });
    }
    for (const subject of cause.subjects) acc.subjects.add(subject);
    for (const indicator of cause.indicators) acc.indicators.add(indicator);
    for (const name of cause.tables) acc.tables.add(name);
    if (cause.kind === 'unmatched') {
      for (const hint of technical.hints) {
        for (const option of hint.options) {
          const code = option.filter((value) => value.length > 0).join(' · ');
          if (code.length > 0) acc.allowed.add(code);
        }
      }
    }
    calc.set(id, acc);
  };

  const byCode = new Map(tables.map((table) => [tableKey(table.tableCode, copyFieldsOf(table).sheetCopyId), table]));
  const sheetTables = new Map<string, { sheet: SheetInfo; codes: Set<string>; first: DocumentTableDto }>();
  for (const table of tables) {
    const sheet = sheetOfTable(table);
    const known = sheetTables.get(sheet.key) ?? { sheet, codes: new Set<string>(), first: table };
    known.codes.add(tableKey(table.tableCode, copyFieldsOf(table).sheetCopyId));
    sheetTables.set(sheet.key, known);
  }
  /*
   * ✎ integ-issues-freshness AC-0 (людина 29.11: «я позаповнював обов'язкові, але помилки ще висять і чекають, поки я
   * перерахую»): сервер віддає проблеми ОСТАННЬОГО прогону, а прогін іде через ~20 с після правки. Колонка «Missing input»,
   * яку збережено після прогону і яка в сітці вже не порожня, зникає одразу; рядок, у якому не лишилось жодної такої
   * колонки, — теж. Комірки, яку очистили (у сітці знову порожня), це не стосується.
   */
  const liveEmpty = new Set<string>();
  for (const live of sources.needsInput) for (const cell of live.cells) liveEmpty.add(calcSavedCellKey(live.tableInstanceId, cell.rowKey, cell.columnCode));
  const calcSaved = sources.calcSaved ?? new Set<string>();
  const lockedMonths = sources.lockedMonths ?? new Set<string>();
  const fresh = (issue: CalculationIssue): CalculationIssue | null => {
    if (calcSaved.size === 0 || issue.kind !== 'MissingInputs') return issue;
    const columns = issue.columns ?? [];
    const table = byCode.get(tableKey(issue.tableCode, issue.sheetCopyId ?? null));
    if (columns.length === 0 || table === undefined) return issue;
    const resolved = (code: string): boolean => {
      const key = calcSavedCellKey(table.tableInstanceId, issue.rowKey, code);
      return calcSaved.has(key) && !liveEmpty.has(key);
    };
    const remaining = columns.filter((column) => !resolved(column.code));
    if (remaining.length === columns.length) return issue;

    return remaining.length === 0 ? null : { ...issue, columns: remaining };
  };
  for (const month of sources.calc) {
    const rows = month.rows;
    // Причини джерела — рівня документа-місяця.
    if ((rows.sourceIssues?.length ?? 0) > 0) {
      // Технічне причини джерела — лише її рядки (той самий ключ причини, що в `buildIssueCauses`).
      const byCause = new Map<string, typeof rows.sourceIssues>();
      for (const issue of rows.sourceIssues ?? []) {
        const key = buildIssueCauses({ ...emptyRows, sourceIssues: [issue] }, tables)[0]?.key ?? '';
        byCause.set(key, [...(byCause.get(key) ?? []), issue]);
      }
      for (const cause of buildIssueCauses({ ...emptyRows, sourceIssues: rows.sourceIssues ?? [] }, tables)) {
        accumulate(null, cause, month.periodKey, undefined, { ...emptyRows, sourceIssues: byCause.get(cause.key) ?? [] });
      }
    }
    for (const { sheet, codes, first } of sheetTables.values()) {
      const own = <T extends { readonly tableCode: string; readonly sheetCopyId?: number | null }>(list: readonly T[]): T[] =>
        list.filter((item) => codes.has(tableKey(item.tableCode, item.sheetCopyId ?? null)));
      // ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-2): крок розрахунку, що впав у рядку, де комірка вже має ВЛАСНУ помилку
      // формули (того ж місяця: `rows` — один місяць), — та сама причина: рядок і як «формула», і як «крок не виконано».
      const formulaRows = new Set(
        own(rows.formulaErrors)
          .filter((error) => error.kind === 'Error')
          .map((error) => `${tableKey(error.tableCode, error.sheetCopyId ?? null)}|${error.rowKey}`),
      );
      const sheetRows: UnmatchedRows = {
        issues: own(rows.issues)
          .filter(isPersonFacingIssue)
          .filter((issue) => issue.kind !== 'StepError' || !formulaRows.has(`${tableKey(issue.tableCode, issue.sheetCopyId ?? null)}|${issue.rowKey}`))
          .filter((issue) => {
            if (issue.kind !== 'MissingInputs' || lockedMonths.size === 0) return true;
            const table = byCode.get(tableKey(issue.tableCode, issue.sheetCopyId ?? null));
            return !isLockedMissingInput(issue, table?.tableDefId, month.periodKey, lockedMonths);
          })
          .flatMap((issue) => {
            const shown = fresh(issue);
            return shown === null ? [] : [shown];
          })
          .filter((issue) => {
          if (ConsequenceExempt.has(issue.kind)) return true;
          const table = byCode.get(tableKey(issue.tableCode, issue.sheetCopyId ?? null));
          if (table === undefined) return true;
          const consequence =
            requiredRows.has(requiredRowKey(table.tableInstanceId, issue.rowKey, null)) ||
            (sources.yearLayout && requiredRows.has(requiredRowKey(table.tableInstanceId, issue.rowKey, month.periodKey)));
          if (consequence) absorbedRows.add(`${String(table.tableInstanceId)}|${issue.rowKey}`);
          return !consequence;
        }),
        hints: own(rows.hints),
        formulaErrors: own(rows.formulaErrors),
        finishedAt: null,
        sourceIssues: [],
      };
      if (sheetRows.issues.length === 0 && sheetRows.formulaErrors.length === 0) continue;
      const truncated = formulaErrorsTruncated(rows);
      for (const cause of buildIssueCauses(sheetRows, tables)) {
        accumulate(sheet, cause, month.periodKey, first, causeRows(sheetRows, cause, byInstance), truncated && cause.unit === 'cells');
      }
    }
  }
  for (const [id, acc] of calc) {
    const { cause, sheet } = acc;
    const months = monthsLabel(acc.months);
    const severity: IssueSeverity =
      cause.kind === 'formula' ||
      cause.kind === 'sourceDocument' ||
      cause.kind === 'sourceNotApproved' ||
      cause.kind === 'sourceProjectMissing' ||
      cause.kind === 'blocked' ||
      cause.kind === 'stepError'
        ? 'error'
        : 'warning';
    const entries = [...acc.cells.values()].map(({ cell, month }): IssueEntry => {
      const table = byInstance.get(cell.tableInstanceId);
      return {
        key: `${String(month)}:${String(cell.tableInstanceId)}:${cell.rowKey}:${cell.columnCode ?? ''}`,
        where: joinWhere([
          atLineStart(names.rowName(cell.tableInstanceId, cell.rowKey, cell.rowNumber)),
          cell.columnCode === null || cause.unit === 'rows' ? null : names.columnName(cell.tableInstanceId, cell.columnCode),
          acc.tables.size > 1 && table !== undefined ? tableName(table) : null,
          sources.yearLayout || new Set(acc.months).size > 1 ? monthLabel(month) : null,
        ]),
        text: null,
        target: { type: 'cell', tableInstanceId: cell.tableInstanceId, rowKey: cell.rowKey, columnCode: cell.columnCode },
        pending: false,
      };
    });
    const firstCell: IssueTarget | null = cause.target === null ? (entries[0]?.target ?? null) : { type: 'cell', ...cause.target };
    const source = cause.source;
    const sourceTarget: IssueTarget | null =
      source !== undefined && source.documentId !== null ? { type: 'source', documentId: source.documentId, periodKey: source.periodKey } : null;
    // ✎ fx-source-stream-ambiguous-text: неоднозначна умова — причина у формулі рядка, тож перехід спершу до рядка.
    const sourceFirst = source !== undefined && cause.kind !== 'sourceAmbiguous';
    const target: IssueTarget | null =
      cause.kind === 'sourceDocument'
        ? { type: 'sourceDocument', periodKey: Math.min(...acc.months), templateCode: cause.sourceTemplateCode ?? null }
        : sourceFirst
          ? (sourceTarget ?? firstCell)
          : (firstCell ?? sourceTarget);
    const text = calcText(cause.kind, {
      months,
      subjects: namesOf([...acc.subjects]),
      indicators: namesOf([...acc.indicators]),
      allowed: allowedCodesOf(acc.allowed),
      cause: cause.kind === 'formula' ? calcErrorCause(cause.errorCode ?? '') : '',
      changedData: (source?.sourceChangedAt ?? null) !== null,
    });
    const tableNames = [...acc.tables];
    items.push({
      id: `calc:${id}`,
      sheetKey: sheet?.key ?? null,
      sheetName: sheet?.name ?? '',
      sheetKeys:
        sheet === null
          ? [
              ...new Set(
                [...acc.cells.values()].flatMap(({ cell }) => {
                  const owner = byInstance.get(cell.tableInstanceId);
                  return owner === undefined ? [] : [sheetOfTable(owner).key];
                }),
              ),
            ]
          : [sheet.key],
      kind: sheet === null ? 'source' : 'calc',
      severity,
      problem: text.problem,
      where:
        sheet === null
          ? joinWhere([source?.label ?? t('inspector.issues.calc.sourceHidden'), months])
          : joinWhere([tableNames.length === 1 ? tableNames[0]!.split(' · ').slice(-1)[0] : t('inspector.issues.tables', { count: tableNames.length }), months]),
      why: text.why,
      // ✎ P-1204-ISSUES-FINAL (AC-3): лічильник = кількість у «Show N places» (власні комірки причини); не оновлені залежні — окремо.
      count: cause.unit === 'cells' ? acc.count - acc.dependent : acc.count,
      dependent: acc.dependent,
      unit: cause.unit,
      atLeast: acc.atLeast,
      entries,
      target,
      targetLabel: cause.kind === 'sourceDocument' || target?.type === 'source' ? 'openHse400' : 'goTo',
      secondary: cause.kind === 'sourceDocument' ? firstCell : null,
      details: [
        // ✎ docvalue-missing-message: відома причина (немає складу HSE400) — людський рядок, код лишається технічним.
        ...(cause.kind === 'sourceDocument' && cause.errorCode === '#N/A' ? [calcErrorCause(cause.errorCode)] : []),
        ...(cause.errorCode === null ? [] : [t('inspector.issues.errorCode', { code: cause.errorCode })]),
        ...(tableNames.length > 1 ? [tableNames.join(', ')] : []),
      ],
      calcMonths: [...new Set(acc.months)].sort((a, b) => a - b),
      technical: acc.technical,
      causeKind: cause.kind,
      tableDefId: acc.tables.size === 1 ? (acc.firstTable?.tableDefId ?? null) : null,
      periods: sources.yearLayout ? [...new Set(acc.months)].sort((a, b) => a - b) : [],
      focusKeys: [],
      order: order(sheet, sheet === null ? 'source' : 'calc', severity, acc.firstTable),
    });
  }

  // ── 4. Рядки з утраченим посиланням (сітки) ──────────────────────────────────────────────────────────────
  for (const table of sources.attention) {
    if (table.periodKey !== sources.periodKey) continue;
    // ✎ F13-p210: попередження перевірки на рядку — уже пункт перевірки вище.
    const rows = table.rows.filter((row) => row.severity !== 'Warning');
    const dto = byInstance.get(table.tableInstanceId);
    if (rows.length === 0 || dto === undefined) continue;
    const sheet = sheetOfTable(dto);
    const entries = rows.map((row): IssueEntry => ({
      key: row.key,
      where: atLineStart(row.rowLabel || rowKeyText(row.rowKey, row.rowOrdinal)),
      text: row.reason,
      target: { type: 'cell', tableInstanceId: table.tableInstanceId, rowKey: row.rowKey, columnCode: null },
      pending: false,
      focusKey: row.key,
    }));
    items.push({
      id: `link:${String(table.tableInstanceId)}`,
      sheetKey: sheet.key,
      sheetName: sheet.name,
      kind: 'link',
      severity: 'error',
      problem: t('inspector.issues.link.problem'),
      where: tableName(dto),
      why: rows.length === 1 ? rows[0]!.reason : t('inspector.issues.link.why'),
      count: entries.length,
      unit: 'rows',
      atLeast: false,
      entries,
      target: entries[0]?.target ?? null,
      targetLabel: 'goTo',
      secondary: null,
      details: [],
      calcMonths: [],
      technical: [],
      causeKind: null,
      tableDefId: dto.tableDefId,
      periods: [],
      focusKeys: entries.map((entry) => entry.key),
      order: order(sheet, 'link', 'error', dto),
    });
  }

  // ── 5. Ворота подання рівня документа (✎ P-1204-ISSUES-FINAL, issues-dedup-gates AC-0/1) ─────────────────────────
  // Ворота — те саме, що вже сказали живі пункти (місяць джерела → причина джерела; сироти → рядки сіток): «одна причина —
  // один елемент». Лишаються лише ворота БЕЗ живого пункту — зі своїм видом, текстом «чому» й ціллю (HSE400).
  // «Іде перерахунок» — не пункт, а стан (`calcState: 'pending'`): дії в ньому немає, мине сам.
  let recalcPending = false;
  const liveCause = (cause: IssueCauseKind, period: number): boolean =>
    items.some((item) => item.causeKind === cause && (item.calcMonths.length === 0 || item.calcMonths.includes(period)));
  const hasLinkItem = items.some((item) => item.kind === 'link');
  const gateGroups = new Map<GateKind, ValidationFindingDto[]>();
  for (const { gate, finding } of gates) {
    const period = finding.periodKey ?? sources.periodKey;
    if (gate === 'recalcPending') {
      recalcPending = true;
      continue;
    }
    if (gate === 'sourceMonth' && liveCause('sourceNotApproved', period)) continue;
    if (gate === 'sourceProject' && liveCause('sourceProjectMissing', period)) continue;
    if (gate === 'orphans' && hasLinkItem) continue;
    gateGroups.set(gate, [...(gateGroups.get(gate) ?? []), finding]);
  }
  for (const [gate, findings] of gateGroups) {
    const first = findings[0]!;
    const severity: IssueSeverity = first.severity === 'Error' ? 'error' : 'warning';
    const kind: IssueKind = gate === 'orphans' ? 'link' : gate === 'other' ? 'gate' : 'source';
    const sourceGate = gate === 'sourceMonth' || gate === 'sourceProject';
    const periods = uniqueSorted(findings.map((finding) => finding.periodKey ?? sources.periodKey));
    const entries = findings.map((finding, index): IssueEntry => {
      const period = finding.periodKey ?? sources.periodKey;

      return {
        key: `gate:${gate}#${String(index)}`,
        where: sources.yearLayout || findings.length > 1 ? monthLabel(period) : '',
        text: null,
        target: sourceGate ? { type: 'sourceDocument', periodKey: period, templateCode: null } : null,
        pending: false,
      };
    });
    items.push({
      id: `gate:${gate}`,
      sheetKey: null,
      sheetName: '',
      sheetKeys: [],
      kind,
      severity,
      problem: first.message,
      where: sources.yearLayout || periods.length > 1 ? monthsLabel(periods) : '',
      why: gateWhy(gate),
      count: entries.length,
      unit: sourceGate ? 'months' : 'issues',
      atLeast: false,
      entries,
      target: entries[0]?.target ?? null,
      targetLabel: sourceGate ? 'openHse400' : 'goTo',
      secondary: null,
      details: [],
      calcMonths: [],
      technical: [],
      causeKind: null,
      tableDefId: null,
      periods: sources.yearLayout ? periods : [],
      focusKeys: [],
      order: order(null, kind, severity),
    });
  }

  items.sort((a, b) => a.order - b.order || a.problem.localeCompare(b.problem));

  // Одне місце — розгортати нічого: рядок (і колонку) називає сам пункт.
  const located = items.map((item) => {
    const only = item.entries.length === 1 ? item.entries[0] : undefined;
    const placed = only === undefined || only.where.length === 0 ? item : { ...item, where: joinWhere([item.where, only.where]) };
    return placed.kind === 'required' && absorbsCalc(placed, absorbedRows) && templateRequired.has(placed.id)
      ? { ...placed, why: joinSentences(placed.why, t('inspector.issues.required.notCalculated')) }
      : placed;
  });

  const calcState = recalcPending ? 'pending' : (sources.calcState ?? null);

  return { items: located, checked: sources.messages !== null, calcState };
}

/** «Чому» воріт документа — ключі літералами (сторож каталогу). */
function gateWhy(gate: GateKind): string {
  switch (gate) {
    case 'sourceMonth':
      return t('inspector.issues.why.gateSourceMonth');
    case 'sourceProject':
      return t('inspector.issues.why.gateSourceProject');
    case 'orphans':
      return t('inspector.issues.why.gateOrphans');
    case 'recalcPending':
    case 'hidden':
    case 'other':
      return t('inspector.issues.why.blocksSubmit');
  }
}

/** Види проблем розрахунку, що НЕ є наслідком порожньої обов'язкової комірки (власна причина рядка). */
const ConsequenceExempt: ReadonlySet<string> = new Set(['StepError', 'RowInactive']);

/** Чи вбирає пункт обов'язкового значення рядки, не взяті в розрахунок (ключі `"{екземпляр}|{рядок}"`). */
function absorbsCalc(item: IssueItem, absorbed: ReadonlySet<string>): boolean {
  return item.entries.some((entry) => {
    const target = entry.target;
    if (target === null) return false;
    if (target.type === 'cell') return absorbed.has(`${String(target.tableInstanceId)}|${target.rowKey}`);
    return false;
  }) || item.entries.some((entry) => entry.finding !== undefined && absorbedByFinding(entry.finding, absorbed));
}

function absorbedByFinding(finding: ValidationFindingDto, absorbed: ReadonlySet<string>): boolean {
  if (finding.rowKey === null) return false;
  const suffix = `|${finding.rowKey}`;
  for (const key of absorbed) if (key.endsWith(suffix)) return true;
  return false;
}

function joinSentences(first: string | null, second: string): string {
  return first === null || first.length === 0 ? second : `${first} ${second}`;
}

/**
 * Чому обов'язкове значення — ТЕ САМЕ пояснення, що в живому переліку сітки (`needsInputHint`): шаблон — «без нього
 * аркуш не подати»; вхід методології — названа методологія й «рядок не розраховується». Пункт не змінює слів, коли
 * зауваження перевірки замінить живий перелік.
 */
function requiredWhy(finding: ValidationFindingDto): string {
  if (finding.ruleCode === 'ECR-CELL-0422') return t('grid.needsInput.hintTemplate');

  return needsInputHint({
    rowKey: finding.rowKey ?? '',
    columnCode: finding.columnCode ?? '',
    level: finding.severity === 'Error' ? 'block' : 'warn',
    source: 'methodology',
    methodologies: finding.methodologies ?? [],
    rowIndex: 0,
    columnIndex: 0,
  });
}

/**
 * ✎ integ-issues-stale-consistency AC-2: «чому» відмови подання `ECR-SUB-4221` — за видом відмови, а не одним текстом.
 * Знахідка «результати застарілі» (на таблиці аркуша, `tableDefId ≠ 0`) пояснюється своїм текстом; «приховане»
 * (`hiddenIssues`, `tableDefId = 0`) — як і раніше.
 * ✎ P-1204-ISSUES-FINAL: вид — за `messageKey` відповіді (`isStaleResults`); для результату, збереженого до фіксу (ключа немає),
 * лишається форма відмови (на таблиці, без рядка й колонки).
 */
export function submitBlockedWhy(isStaleResults: boolean, translate: (key: string) => string = t): string {
  return translate(isStaleResults ? 'inspector.issues.why.staleResults' : 'inspector.issues.why.hidden');
}

/** Місяці зауважень (рік — `periodKey` прогону), без повторів, за зростанням. */
function periodsOf(findings: readonly ValidationFindingDto[]): number[] {
  return uniqueSorted(findings.map((finding) => finding.periodKey ?? null));
}

function uniqueSorted(values: readonly (number | null)[]): number[] {
  return [...new Set(values.filter((value): value is number => value !== null))].sort((a, b) => a - b);
}

/**
 * Рядки панелі B78 лише ОДНІЄЇ причини: її комірки помилок формул (причини «формула», HSE400, «не оновлено») або її
 * рядки (причини рядків) — щоб «Details» пункту показував формули, коди й кроки саме цього, а не всього місяця.
 */
function causeRows(rows: UnmatchedRows, cause: IssueCause, byInstance: ReadonlyMap<number, DocumentTableDto>): UnmatchedRows {
  const cells = new Set<string>();
  const rowsOf = new Set<string>();
  for (const cell of cause.cells ?? []) {
    const table = byInstance.get(cell.tableInstanceId);
    if (table === undefined) continue;
    const key = tableKey(table.tableCode, table.sheetCopyId ?? null);
    cells.add(`${key}|${cell.rowKey}|${cell.columnCode ?? ''}`);
    rowsOf.add(`${key}|${cell.rowKey}`);
  }
  const cellsKind = cause.unit === 'cells';

  return {
    ...rows,
    formulaErrors: cellsKind
      ? rows.formulaErrors.filter((error) => cells.has(`${tableKey(error.tableCode, error.sheetCopyId ?? null)}|${error.rowKey}|${error.columnCode}`))
      : [],
    formulaErrorTotal: 0,
    truncatedFormulaErrors: false,
    issues: cellsKind ? [] : rows.issues.filter((issue) => rowsOf.has(`${tableKey(issue.tableCode, issue.sheetCopyId ?? null)}|${issue.rowKey}`)),
    sourceIssues: [],
  };
}

const emptyRows: UnmatchedRows = { issues: [], hints: [], formulaErrors: [], finishedAt: null, sourceIssues: [] };

/** Скільки допустимих кодів назвати в тексті (решта — «…»). */
const AllowedCodesShown = 8;

function allowedCodesOf(allowed: ReadonlySet<string>): string {
  const sorted = [...allowed].sort((a, b) => a.localeCompare(b));
  const shown = sorted.slice(0, AllowedCodesShown).join(', ');

  return sorted.length > AllowedCodesShown ? `${shown}, …` : shown;
}

/** ЩО і ЧОМУ причини розрахунку — ключі літералами (сторож каталогу). */
function calcText(
  kind: IssueCauseKind,
  params: { months: string; subjects: string; indicators: string; allowed: string; cause: string; changedData: boolean },
): { problem: string; why: string } {
  switch (kind) {
    case 'sourceProjectMissing':
      return {
        problem: t('inspector.issues.calc.sourceProjectMissing.problem', { months: params.months }),
        why: t('inspector.issues.calc.sourceProjectMissing.why'),
      };
    case 'sourceNotApproved':
      return { problem: t('inspector.issues.calc.sourceNotApproved.problem', { months: params.months }), why: t('inspector.issues.calc.sourceNotApproved.why') };
    case 'sourceChanged':
      return params.changedData
        ? { problem: t('inspector.issues.calc.sourceChangedData.problem', { months: params.months }), why: t('inspector.issues.calc.sourceChanged.why') }
        : { problem: t('inspector.issues.calc.sourceChanged.problem', { months: params.months }), why: t('inspector.issues.calc.sourceChanged.why') };
    case 'sourceEmptyMonth':
      return { problem: t('inspector.issues.calc.sourceEmptyMonth.problem', { months: params.months }), why: t('inspector.issues.calc.sourceEmptyMonth.why') };
    case 'sourceAmbiguous':
      return { problem: t('inspector.issues.calc.sourceAmbiguous.problem', { months: params.months }), why: t('inspector.issues.calc.sourceAmbiguous.why') };
    case 'sourceOther':
      return { problem: t('inspector.issues.calc.sourceOther.problem', { months: params.months }), why: t('inspector.issues.calc.sourceOther.why') };
    case 'sourceDocument':
      return {
        problem: t('inspector.issues.calc.hse400.problem', { months: params.months }),
        why: params.subjects.length > 0 ? t('inspector.issues.calc.hse400.whyFuels', { fuels: params.subjects }) : t('inspector.issues.calc.hse400.why'),
      };
    case 'formula':
      return {
        problem: t('inspector.issues.calc.formula.problem', { cause: params.cause }),
        why: params.indicators.length > 0 ? t('inspector.issues.calc.formula.whyIndicators', { indicators: params.indicators }) : t('inspector.issues.calc.formula.why'),
      };
    case 'blocked':
      return { problem: t('inspector.issues.calc.blocked.problem'), why: t('inspector.issues.calc.blocked.why') };
    case 'missingInputs':
      return {
        problem: t('inspector.issues.calc.missingInputs.problem'),
        why: params.indicators.length > 0 ? t('inspector.issues.calc.missingInputs.whyColumns', { columns: params.indicators }) : t('inspector.issues.calc.missingInputs.why'),
      };
    case 'rejected':
      return { problem: t('inspector.issues.calc.rejected.problem'), why: t('inspector.issues.calc.rejected.why') };
    case 'unmatched':
      return {
        problem: t('inspector.issues.calc.unmatched.problem'),
        why: params.allowed.length > 0 ? t('inspector.issues.calc.unmatched.whyCodes', { codes: params.allowed }) : t('inspector.issues.calc.unmatched.why'),
      };
    case 'stepError':
      return { problem: t('inspector.issues.calc.stepError.problem'), why: t('inspector.issues.calc.stepError.why') };
    case 'inactive':
      return { problem: '', why: '' };
  }
}

/** Лічильники: для аркуша (його пункти + рівня документа) і для документа. */
export interface IssueTotals {
  readonly sheet: number;
  readonly document: number;
  readonly sheetErrors: number;
  readonly documentErrors: number;
}

/** Чи показувати пункт у «This sheet»: пункт аркуша — на своєму; джерела — лише на аркушах зачеплених рядків (невідомі — на всіх). */
export function issueOnSheet(item: Pick<IssueItem, 'sheetKey' | 'sheetKeys'>, activeSheet: string | null): boolean {
  if (item.sheetKey !== null) return item.sheetKey === activeSheet;
  const keys = item.sheetKeys ?? [];

  return keys.length === 0 || (activeSheet !== null && keys.includes(activeSheet));
}

/** Скільки помилок і попереджень в одній області. */
export interface IssueCounts {
  readonly errors: number;
  readonly warnings: number;
}

/**
 * ✎ fx-issues-counters-1215 (людина, live b74: тост «24 error(s)», кнопка «0 · 49», «This sheet (0)» і червона «!» без
 * пояснення на одному екрані): ОДИН підрахунок для тосту перевірки, кнопки Issues, вкладок і «!» шапки — з явною областю
 * (`sheet` — пункти активного аркуша за `issueOnSheet`, `document` — увесь документ) і рівнем. Кожен показ називає свою
 * область, тож числа не суперечать одне одному.
 */
export interface IssueSummary {
  readonly sheet: IssueCounts;
  readonly document: IssueCounts;
}

export function issueSummary(issues: DocumentIssues, activeSheet: string | null): IssueSummary {
  const sheet = { errors: 0, warnings: 0 };
  const document = { errors: 0, warnings: 0 };
  for (const item of issues.items) {
    const field = item.severity === 'error' ? 'errors' : 'warnings';
    document[field] += item.count;
    if (issueOnSheet(item, activeSheet)) sheet[field] += item.count;
  }

  return { sheet, document };
}

export function issueTotals(issues: DocumentIssues, activeSheet: string | null): IssueTotals {
  const { sheet, document } = issueSummary(issues, activeSheet);

  return {
    sheet: sheet.errors + sheet.warnings,
    document: document.errors + document.warnings,
    sheetErrors: sheet.errors,
    documentErrors: document.errors,
  };
}
