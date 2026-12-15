import { useEffect, useMemo, useRef } from 'react';
import { useQueries, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { DocumentTableDto, TableSliceDto, ValidationFindingDto } from '@/api/types';
import {
  calculationIssuesKey,
  calculationIssuesYearKey,
  getCalculationIssues,
  type CalculationIssues,
} from '@/features/calculationIssues/api';
import { refreshCalcIssues } from '@/features/calculationIssues/refreshIssues';
import { useLockedMonths } from '@/features/calculationIssues/useLockedMonths';
import { calcStatusKey, getCalcStatus } from '../calcStatus/useDocumentCalcStatus';
import type { DocumentCalcStatus } from '../calcStatus/calcStatusModel';
import { useNeedsInputTables } from '@/features/grid/needsInputState';
import { invalidateSlicesForPeriods } from '@/features/grid/sliceCache';
import { noteRunEndRead, noteRunStarted, settleAlreadyRead } from '@/features/grid/sliceReadMarks';
import { rowLabelsOf, useTableAttention } from '@/features/grid/rowAttentionStore';
import { rowKeyText } from '@/features/grid/rowKeyText';
import { t } from '@/shared/i18n';
import { splitIssuesByMonth, type MonthUnmatchedRows } from '../useUnmatchedRows';
import {
  buildDocumentIssues,
  calcFreshnessOf,
  calcSavedCellKey,
  editedCellKey,
  type DocumentIssues,
  type IssueNames,
} from './documentIssuesModel';
import { clearCalcSavedCells, lastSavedSeq, useCalcSavedCells, useSavedCells } from './savedEdits';
import { gateOf } from './documentIssueGates';
import { lockedMonthKey } from '@/features/calculationIssues/lockedMonths';
import { copyFieldsOf, sheetTabKey } from '../sheetCopies/sheetCopyTypes';

export interface DocumentIssuesArgs {
  readonly documentId: number;
  readonly periodKey: number;
  readonly yearLayout: boolean;
  readonly tables: readonly DocumentTableDto[];
  readonly messages: readonly ValidationFindingDto[] | null;
  /** Проблеми розрахунку сторінки: оригінали й відкрита копія (`issuePanels`). */
  readonly calc: readonly MonthUnmatchedRows[];
  /** Відкрита копія аркуша (її проблеми вже в `calc`). */
  readonly activeCopyId: number | null;
  /**
   * ✎ integ-issues-stale-header AC-0: тиха перевірка документа — після кінця перерахунку, якщо показана перевірка казала
   * «ще перераховується» (ворота `recalcPending`): інакше «Recalculating… issues will update» лишався до ручної перевірки.
   */
  readonly revalidate?: (() => void) | null;
}

/**
 * ✎ D-584: ОДНА модель проблем документа для кнопки, бейджа й переліку Issues (`buildDocumentIssues`) — з живих джерел.
 *
 * ⚠ Копії аркушів, крім відкритої: сторінка читає проблеми розрахунку лише оригіналів і відкритої копії, тож решту копій
 * читаємо тут (той самий запит і ключ, що й при відкритті копії, — кеш спільний). Перевірка копій не охоплює (вони
 * перевіряються на своєму поданні), тож інших джерел для них немає.
 */
export function useDocumentIssues({
  documentId,
  periodKey,
  yearLayout,
  tables,
  messages,
  calc,
  activeCopyId,
  revalidate = null,
}: DocumentIssuesArgs): DocumentIssues {
  const queryClient = useQueryClient();
  const waitsForRecalc = useMemo(() => (messages ?? []).some((finding) => gateOf(finding) === 'recalcPending'), [messages]);
  const calcStatus = useRefreshAfterRecalculation(queryClient, documentId, periodKey, waitsForRecalc ? revalidate : null);
  const needsInput = useNeedsInputTables();
  const attention = useTableAttention();
  const saved = useSavedCells(documentId);
  const savedSinceRun = useCalcSavedCells(documentId);
  const calcSaved = useMemo(
    () => new Set(savedSinceRun.cells.map((cell) => calcSavedCellKey(cell.tableInstanceId, cell.rowKey, cell.columnCode))),
    [savedSinceRun],
  );
  const calcState = calcFreshnessOf(calcStatus, savedSinceRun.cells.length);
  const lockedMonths = useLockedMonths(documentId, periodKey, yearLayout, tables);

  const copyIds = useMemo(
    () =>
      [...new Set(tables.map((table) => table.sheetCopyId ?? null))].filter(
        (id): id is number => id !== null && id !== activeCopyId,
      ),
    [tables, activeCopyId],
  );
  const copies = useQueries({
    queries: copyIds.map((copyId) => ({
      queryKey: yearLayout ? calculationIssuesYearKey(documentId, periodKey, copyId) : calculationIssuesKey(documentId, periodKey, copyId),
      queryFn: () => getCalculationIssues(documentId, periodKey, copyId, yearLayout),
      retry: false,
    })),
    combine: dataOfResults,
  });

  const allCalc = useMemo(() => {
    const extra = copyIds.flatMap((copyId, index) => copyMonths(periodKey, copyId, copies[index] ?? null, yearLayout));
    return extra.length === 0 ? calc : [...calc, ...extra];
  }, [calc, copies, copyIds, periodKey, yearLayout]);

  const edited = useMemo(() => {
    const keys = new Set<string>();
    for (const cell of saved.cells) {
      const table = tables.find((candidate) => candidate.tableInstanceId === cell.tableInstanceId);
      if (table === undefined) continue;
      keys.add(editedCellKey(table.tableDefId, cell.rowKey, cell.columnCode));
      keys.add(editedCellKey(table.tableDefId, cell.rowKey, null));
    }
    return keys;
  }, [saved, tables]);

  const issues = useMemo(
    () =>
      buildDocumentIssues({
        tables,
        periodKey,
        yearLayout,
        messages,
        calc: allCalc,
        needsInput,
        attention,
        edited,
        names: namesFrom(queryClient, periodKey, rowLabelsOf(attention), tables),
        calcSaved,
        lockedMonths,
        // ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-4): свіжість іде в модель — поки йде перерахунок, «застаріло» з ручним
        // «Перерахувати» не показується.
        calcState,
      }),
    // `needsInput` змінюється й тоді, коли сітка прочитала зріз, — назви рядків із кешу зрізів тоді вже є.
    [tables, periodKey, yearLayout, messages, allCalc, needsInput, attention, edited, queryClient, calcSaved, calcState, lockedMonths],
  );

  // ✎ fx-issues-counters-1215: аркуші, чий місяць сторінки ПОДАНО чи ЗАТВЕРДЖЕНО (`lockedMonths`), — порожній «This sheet»
  // пояснює, чому порожні входи не рахуються (людина бачила порожні «*» поруч із «Nothing to fix»).
  const lockedSheets = useMemo(() => {
    const keys = new Set<string>();
    if (lockedMonths.size === 0) return keys;
    for (const table of tables) {
      if (lockedMonths.has(lockedMonthKey(table.tableDefId, periodKey))) keys.add(sheetTabKey(table.sheetCode, copyFieldsOf(table).sheetCopyId));
    }
    return keys;
  }, [lockedMonths, tables, periodKey]);

  return useMemo(() => ({ ...issues, lockedSheets }), [issues, lockedSheets]);
}

/**
 * ✎ D-584 (живий прохід 28.11): автоперерахунок після правки завершився («Recalculated 8:31 PM»), сервер уже віддавав
 * рядок 1 як «бракує входу», а Issues до перезавантаження показував його під «жодне правило не підійшло». Тепер той самий
 * сигнал, що й у чипа розрахунку (`calc-status`: задач не лишилось, новий `calculatedAt`), перечитує ВСІ переліки
 * проблем розрахунку документа (оригінали, кожна копія, рік).
 *
 * ⚠ Спостерігач без власного опитування (`enabled: false`): опитує чип; тут лише читається той самий ключ кешу.
 */
function useRefreshAfterRecalculation(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
  revalidate: (() => void) | null,
): DocumentCalcStatus | undefined {
  const revalidateRef = useRef(revalidate);
  revalidateRef.current = revalidate;
  const status = useQuery({
    queryKey: calcStatusKey(documentId, periodKey),
    queryFn: () => getCalcStatus(documentId, periodKey),
    enabled: false,
  });
  // Відповідь без очікуваної форми (порожнє тіло, старший сервер) — «не знаємо», як у чипа (`validCalcStatus`).
  const raw: unknown = status.data;
  const data = raw !== null && typeof raw === 'object' && Array.isArray((raw as { activeJobs?: unknown }).activeJobs) ? status.data : undefined;
  const running = data?.activeJobs.length ?? 0;
  const signal = data === undefined ? null : `${data.calculatedAt ?? ''}|${String(running)}`;
  const last = useRef<{ documentId: number; signal: string | null }>({ documentId, signal });
  /*
   * ✎ integ-issues-freshness AC-0: номер збереження, з яким почався прогін, — після його кінця «збережене після прогону»
   * знімається лише до цього номера: правка, зроблена ПІД ЧАС прогону, ним не врахована й чекає наступного.
   */
  const runFrom = useRef<number | null>(null);
  useEffect(() => {
    const before = last.current;
    last.current = { documentId, signal };
    if (before.documentId !== documentId) runFrom.current = null;
    if (running > 0 && runFrom.current === null) {
      runFrom.current = lastSavedSeq();
      noteRunStarted(documentId, periodKey);
    }
    if (before.documentId !== documentId || before.signal === null || signal === null || before.signal === signal) return;
    // Лише завершення: задач не лишилось (новий прогін чи зникла задача).
    if (running === 0) {
      // ✎ integ-issues-stale-header-2: прогін, якого чип не застав (вікно злиття 3 с, малий документ — почався й закінчився між
      // двома опитуваннями), — позначки `settle` стосуються ПОПЕРЕДНЬОГО прогону (`noteRunStarted` цього не бачив), тож
      // «вже перечитано» тут неправда: Issues лишався б зі старою проблемою до Validate.
      const runSeen = runFrom.current !== null;
      clearCalcSavedCells(documentId, runFrom.current ?? lastSavedSeq());
      runFrom.current = null;
      // ✎ integ-fx-grid-requests AC-2: `settle` задачі правки вже перечитав зрізи й переліки ПІСЛЯ початку цього прогону (коли
      // попереду нього прогонів не було) — ті самі запити вдруге не йдуть.
      if (!runSeen || !settleAlreadyRead(documentId, periodKey)) {
        refreshCalcIssues(queryClient, documentId);
        // ⛔ integ-fx-grid-freshness AC-1 (тестер A-01: Emission 24 замість 60 до F5): колонки методологій пише ЦЕЙ прогін, а не
        // задача формул правки — сітка перечитувала зрізи лише по її кінці (`settleRecalculation`, посеред розрахунку). Кінець
        // прогону `calc-status` — ще одне перечитування зрізів документа за період (змонтовані — запит, решта — «застарілі»).
        void invalidateSlicesForPeriods(queryClient, documentId, [periodKey]);
      }
      noteRunEndRead(documentId, periodKey);
      // ✎ integ-issues-stale-header AC-0: збережена перевірка — знімок «ще перераховується»; після кінця прогону — свіжа.
      revalidateRef.current?.();
    }
  }, [queryClient, documentId, periodKey, signal, running]);

  return data;
}

/** Дані запитів копій (`useQueries.combine`): модульна функція — стабільне посилання. */
function dataOfResults(results: readonly { readonly data?: CalculationIssues | undefined }[]): (CalculationIssues | null)[] {
  return results.map((result) => result.data ?? null);
}

/** Проблеми розрахунку однієї копії — тим самим розкладом, що й сторінка (рік — по місяцях). */
function copyMonths(periodKey: number, copyId: number, data: CalculationIssues | null, yearLayout: boolean): MonthUnmatchedRows[] {
  if (data === null) return [];
  if (yearLayout) return splitIssuesByMonth(periodKey, undefined, data, copyId, null);
  const own = <T extends { readonly sheetCopyId?: number | null }>(list: readonly T[] | null | undefined): T[] =>
    (list ?? []).filter((item) => item.sheetCopyId === copyId);
  const formulaErrors = own(data.formulaErrors);

  return [
    {
      periodKey,
      rows: {
        issues: own(data.items),
        hints: own(data.tables),
        finishedAt: null,
        formulaErrors,
        formulaErrorTotal: Math.max(data.formulaErrorTotal ?? 0, formulaErrors.length),
        sourceIssues: [],
      },
    },
  ];
}

/**
 * Назви рядків і колонок: зріз таблиці в кеші (сітка його вже читала) — підпис рядка й заголовок колонки; інакше підпис,
 * відомий сітці (рядки «уваги»), «Row N» за номером із сервера, або код.
 */
export function namesFrom(
  queryClient: QueryClient,
  periodKey: number,
  labels: ReadonlyMap<string, string>,
  tables: readonly DocumentTableDto[],
): IssueNames {
  const slice = (tableInstanceId: number): TableSliceDto | undefined =>
    queryClient.getQueryData<TableSliceDto>(queryKeys.slices.one(tableInstanceId, periodKey));
  const defOf = new Map(tables.map((table) => [table.tableInstanceId, table.tableDefId]));

  return {
    rowName: (tableInstanceId, rowKey, rowNumber) => {
      const rows = slice(tableInstanceId)?.rows;
      const index = rows?.findIndex((row) => row.rowKey === rowKey) ?? -1;
      const label = index >= 0 ? rows?.[index]?.label : null;
      const known = labels.get(`${String(defOf.get(tableInstanceId) ?? '')}:${rowKey}`);
      const named = typeof label === 'string' && label.trim().length > 0 ? label : known;
      const ordinal = index >= 0 ? index + 1 : rowNumber;
      const position = typeof ordinal === 'number' && ordinal > 0 ? t('permits.history.rowPosition', { n: String(ordinal) }) : null;

      // ✎ fx-live-leftovers AC-3: «Row 1 (назва)» — і номер, і назва; лише назва — як було; лише номер — «Row 1».
      if (named !== undefined) return position === null ? named : `${position} (${named})`;

      return position ?? rowKeyText(rowKey);
    },
    columnName: (tableInstanceId, columnCode) => {
      const column = slice(tableInstanceId)?.columns.find((candidate) => candidate.code === columnCode);

      return column !== undefined && column.header.length > 0 ? column.header : columnCode;
    },
  };
}
