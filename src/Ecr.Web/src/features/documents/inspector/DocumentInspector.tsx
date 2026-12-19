import {
  Suspense,
  lazy,
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type JSX,
  type KeyboardEvent,
  type ReactNode,
  type RefObject,
} from 'react';
import { ActionIcon, Badge, Box, Button, Group, SegmentedControl, Tabs, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { useCellChanges } from '@/features/audit/api';
import { cellAuthorHint, cellAuthorName } from '@/features/audit/authorOptions';
import { cellChangeReasonText } from '@/features/audit/cellChangeReason';
import { useTableStatus } from '@/features/documents/api';
import { attentionForPeriod, useAttentionFocus, useTableAttention, type TableAttention } from '@/features/grid/rowAttentionStore';
import { formatDateOnly } from '@/shared/format/dateOnly';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { yearLabel } from '@/features/documents/yearLayout';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';
import { Timestamp } from '@/shared/ui/Timestamp';
import { useUrlState } from '@/shared/ui/useUrlState';
import { closeCellSplit, requestCellSplit, useCellSplitRequest } from '@/features/permits/history/splitRequest';
import { clearInspectedCell, useInspectedCell, type InspectedCell } from './inspectedCell';
import { addressChip, countOrDash, tableTitleOf } from './inspectorModel';
import { atLineStart } from '@/features/grid/rowKeyText';
import { LockedRows } from './LockedRows';
import { InspectorResizeHandle } from './InspectorResizeHandle';
import { SheetLog, type InspectorSheet, type SheetLogTarget } from './SheetLog';
import './inspector.css';
import { createPortal } from 'react-dom';
import { useHeadSlot } from '../header/headSlots';
import { provenanceFrom, provenanceLines } from './cellProvenance';
import { NoticeList, useNoticeCount } from '../notices/NoticeLine';
import { useStatusRequests, type InspectorRequest } from '../notices/useOpenStatus';
import type { MonthUnmatchedRows } from '../useUnmatchedRows';
import { issueErrorsKey } from '../issues/issueErrorsKey';
import { useQueryClient } from '@tanstack/react-query';
import { auditValueText } from '@/features/audit/auditValue';
import { issueOnSheet, issueSummary, issueTotals, type IssueTarget, type IssueTotals } from '../issues/documentIssuesModel';
import { IssuesPanel, PermitSplitRule, triggerLabel } from '../issues/IssuesPanel';
import { useIssueRecalcAction } from '../issues/issueRecalcAction';
import { useDocumentIssues } from '../issues/useDocumentIssues';
import type { SavedCell } from '../issues/savedEdits';
import { useSilentRevalidation } from '../issues/useSilentRevalidation';

export type { InspectorSheet, SheetLogTarget } from './SheetLog';
export { IssuesPageSize, PermitSplitRule } from '../issues/IssuesPanel';

/** Feature (j): the permit history of a row / the parts of a split month in Info — lazy (`D-132`). */
const RowPermitSection = lazy(async () => ({
  default: (await import('@/features/permits/history/RowPermitSection')).RowPermitSection,
}));

/** Feature (j): the split dialog — loaded only when someone asks to split a month. */
const CellSplitDialogHost = lazy(async () => ({
  default: (await import('@/features/permits/history/CellSplitDialogHost')).CellSplitDialogHost,
}));

/**
 * D-463 «Звідки це значення» — лінивий чанк (`D-132`): секцію бачать лише у вкладці Info і лише для комірки,
 * яку живить мапінг PI; решта комірок не платить ні байтом бандла.
 */
const CellSourceSection = lazy(async () => ({
  default: (await import('@/features/piData/CellSourceSection')).CellSourceSection,
}));

/** ✎ R3 F2 (AC-8): «counted by / not counted by» of the row — lazy chunk, only in Info for a chosen cell. */
const RowCalculationSection = lazy(async () => ({
  default: (await import('./RowCalculationSection')).RowCalculationSection,
}));

/**
 * Інспектор документа справа: вкладки Issues / History / Info / Messages (`UI-25`).
 *
 * Макет: `docs/design/hybrid/screen-document.js` (`#doc-insp`, `renderInspector`,
 * `openInspector`/`closeInspector`), KIT.md §4 (`.aside` 320px, ЗАКРИТИЙ за
 * замовчуванням). Поведінка — `DIRECTIVE-15-FRONTEND.md`, `D15-16`.
 *
 * ⛔ Не `DetailDrawer`: Mantine `Drawer` зашиває `role="dialog"`/`aria-modal`,
 * а інспектор — немодальна колонка поруч із сіткою (правило `L2`:
 * закритий — `queryByRole('complementary') === null`, відкритий — `<aside>`).
 * Стан — у `?panel=issues|history|info|status`, тож відкритий інспектор
 * переживає перезавантаження й надсилається посиланням.
 *
 * ⛔ Фокус: відкриття ставить його на активну вкладку, закриття (`Esc` або
 * хрестик) повертає тому, хто відкривав (кнопка «K issues», «History»,
 * «Validate»); якщо того вже немає в DOM — на кнопку зауважень.
 *
 * ✎ D-584 (людина 28.11): Issues — ОДНА модель проблем документа (`useDocumentIssues`): перевірка, порожні обов'язкові
 * комірки, проблеми розрахунку, рядки з утраченим посиланням. Кнопка над сіткою, бейдж вкладки й перелік рахують те
 * саме. Вкладка `status` — лише службові повідомлення («Messages»); її немає, поки їх немає.
 */
// ✎ DOCUX L7: `status` — службові повідомлення екрана документа (рядок над сіткою показує лише найважливіше).
export type InspectorTab = 'issues' | 'history' | 'info' | 'status';

const Tabs3: readonly InspectorTab[] = ['issues', 'history', 'info', 'status'];

/** Макет: на ≤ 1180px інспектор — шар поверх сітки й закривається після переходу. */
const NarrowQuery = '(max-width: 1180px)';

const PanelParam = 'panel';

function asTab(value: string | null): InspectorTab | null {
  return Tabs3.includes(value as InspectorTab) ? (value as InspectorTab) : null;
}

export interface DocumentInspectorProps {
  readonly documentId: number;
  readonly periodKey: number;
  /**
   * ✎ LAND-YEAR L7b: документ «рік» (`YearWithMonthColumns`): шапка й Issues називають рік, кожне зауваження — свій
   * місяць (`periodKey` прогону з `GET validation?year=true`), журнал аркуша — усі місяці з позначкою, Info — місяць-власник
   * комірки і зауваження таблиці за рік. Не задано — копія на місяць, усе як раніше.
   */
  readonly yearLayout?: boolean;
  /** Структура документа з `GET …/tables` — ЛИШЕ видимі людині таблиці. */
  readonly tables: readonly DocumentTableDto[];
  /** Зауваження останньої перевірки; `null` — не перевіряли. */
  readonly messages: readonly ValidationFindingDto[] | null;
  /** Перехід до адреси зауваження (`ФВ-5.6`) — та сама дія, що й у сторінки. */
  readonly onSelectFinding: (finding: ValidationFindingDto) => void;
  /**
   * Лічильник свіжих перевірок: щойно він зростає і зауваження є, Issues
   * відкривається сам (макет: `runValidate` → `openInspector('issues')`).
   */
  readonly validatedSeq?: number | undefined;
  /**
   * ✎ TC: extra buttons of the same row, between "Issues" and "History" (the "Discussion" button of the table chat,
   * mockup order Issues · Discussion · History). The inspector does not know what they are.
   */
  readonly extraTriggers?: ReactNode;
  /** Активний аркуш сторінки: його журнал показує History без вибраної комірки; `null` - аркуша немає. */
  readonly sheet?: InspectorSheet | null | undefined;
  /** ✎ D-584: ключ вкладки активного аркуша (`?sheet=`) і його копія — «This sheet» в Issues. */
  readonly activeSheetKey?: string | null | undefined;
  readonly activeCopyId?: number | null | undefined;
  /** Перехід у комірку з рядка журналу аркуша (той самий шлях, що й для зауважень). */
  readonly onOpenCell?: ((target: SheetLogTarget) => void) | undefined;
  /**
   * ✎ UAT 08.11: коли пройшла показана перевірка — відомо лише для прогону в цій вкладці (сервер час
   * збереженого результату не віддає); `null` — невідомо.
   */
  readonly checkedAt?: Date | null | undefined;
  /**
   * ✎ D-584: проблеми розрахунку (місяці; оригінали й відкрита копія) — пункти Issues. Не задано — немає.
   */
  readonly calcIssues?: readonly MonthUnmatchedRows[] | undefined;
  /** ✎ D-584: перехід у рядок/комірку таблиці (причини розрахунку, обов'язкові комірки). */
  readonly onRevealCell?: ((tableInstanceId: number, rowKey: string, columnCode: string | null) => void) | undefined;
  /**
   * «Open HSE400» місяця — документ шаблону-джерела (`templateCode` з сервера; `null` — будь-яке джерело документа);
   * `false` — документа не знайдено.
   */
  readonly onOpenSourceDocument?: ((periodKey: number, templateCode: string | null) => Promise<boolean>) | undefined;
  /** Відкрити документ-джерело (причини джерела HSE400). */
  readonly onOpenSource?: ((documentId: number, periodKey: number) => void) | undefined;
  /** «Check document» у Issues (та сама дія, що «Validate»). */
  readonly onValidate?: (() => void) | undefined;
  /** ✎ D-584: тиха перевірка після збереження (без тосту); не задано — вимкнено. */
  readonly onRevalidate?: ((cells: readonly SavedCell[]) => Promise<void>) | undefined;

  /** Технічні деталі розрахунку (право `Calculation.View`). */
  readonly canViewCalculation?: boolean;
  readonly userId?: number | undefined;
}

const NoCalc: readonly MonthUnmatchedRows[] = [];

export function DocumentInspector({
  documentId,
  periodKey,
  yearLayout = false,
  tables,
  messages,
  onSelectFinding,
  validatedSeq,
  extraTriggers,
  sheet = null,
  activeSheetKey = null,
  activeCopyId = null,
  onOpenCell,
  checkedAt = null,
  calcIssues = NoCalc,
  onRevealCell,
  onOpenSourceDocument,
  onOpenSource,
  onValidate,
  onRevalidate,
  canViewCalculation = false,
  userId,
}: DocumentInspectorProps): JSX.Element {
  const [panel, setPanel] = useUrlState(PanelParam);
  const [, setSheetParam] = useUrlState('sheet');
  // ✎ issue-recalc-action: дія перерахунку рядка дій сторінки (знімок стабільний — IssuesPanel у memo).
  const recalcAction = useIssueRecalcAction();
  const noticeCount = useNoticeCount();
  const [historyMode, setHistoryMode] = useState<HistoryMode>('sheet');
  const tab = asTab(panel);
  const opened = tab !== null;

  const issuesButton = useRef<HTMLButtonElement>(null);
  const opener = useRef<HTMLElement | null>(null);
  const aside = useRef<HTMLElement>(null);
  const focusTabOnOpen = useRef(false);

  // ✎ D-584: ОДНА модель — кнопка, бейдж вкладки й перелік.
  // ✎ integ-issues-stale-header AC-0: кінець перерахунку, якого чекала показана перевірка, — тиха перевірка ще раз.
  const revalidateAfterRecalc = useMemo(
    () => (onRevalidate === undefined ? null : () => void onRevalidate([]).catch(() => undefined)),
    [onRevalidate],
  );
  const issues = useDocumentIssues({
    documentId,
    periodKey,
    yearLayout,
    tables,
    messages,
    calc: calcIssues,
    activeCopyId,
    revalidate: revalidateAfterRecalc,
  });
  const totals = useMemo(() => issueTotals(issues, activeSheetKey), [issues, activeSheetKey]);
  // ✎ fx-issues-counters-1215: ОДИН підсумок з явною областю для кнопки, вкладок, тосту «Validate» і «!» шапки.
  const summary = useMemo(() => issueSummary(issues, activeSheetKey), [issues, activeSheetKey]);
  useSilentRevalidation(documentId, onRevalidate ?? null);
  // ✎ integ-fx-grid-freshness AC-2: «!» шапки — з цієї ж моделі (`issueErrorsKey`), а не з сирого `errorCount` таблиць.
  // Перевірки ще немає (`messages` — `null`) — модель про помилки перевірки не знає: `null`, шапка лишається на сирому числі.
  const queryClient = useQueryClient();
  const published = messages == null ? null : summary;
  useEffect(() => {
    queryClient.setQueryData(issueErrorsKey(documentId, periodKey), published);
  }, [queryClient, documentId, periodKey, published]);

  // Закриті місяці ЦЬОГО періоду (публікують сітки) — довідка під переліком, не проблема.
  const allAttention = useTableAttention();
  const locked = useMemo(
    () => attentionForPeriod(allAttention, periodKey).filter((table) => (table.lockedRows?.length ?? 0) > 0 || table.lockedMonths !== null),
    [allAttention, periodKey],
  );

  // ⛔ N3-09: `takeFocus` - лише для відкриття ЛЮДИНОЮ (кнопка). Автовідкриття після перевірки приходить
  // асинхронно (збереження набраного до 3 с + запит) і не має красти фокус із редактора комірки.
  const open = (next: InspectorTab, takeFocus = true): void => {
    const active = document.activeElement;
    if (active instanceof HTMLElement && aside.current?.contains(active) !== true) opener.current = active;
    focusTabOnOpen.current = takeFocus;
    setPanel(next);
  };

  // ✎ DOCUX L7: «Details / Review» повідомлення відкриває Messages; ✎ D-584: «Show issues» — Issues.
  const openRequestedRef = useRef((next: InspectorRequest) => open(next));
  openRequestedRef.current = (next: InspectorRequest) => open(next);
  useStatusRequests(useCallback((next: InspectorRequest) => openRequestedRef.current(next), []));

  const close = (refocus: boolean): void => {
    setPanel(null);
    if (!refocus) return;

    const target = opener.current?.isConnected === true ? opener.current : issuesButton.current;
    // ⚠ Після розмонтування `<aside>`: інакше фокус лишився б на зниклому вузлі.
    window.setTimeout(() => target?.focus(), 0);
  };

  const toggle = (next: InspectorTab): void => {
    if (tab === next) close(true);
    else open(next);
  };

  // Фокус на активну вкладку щойно інспектор відкрився з кнопки (не з адреси при
  // завантаженні: тоді фокус лишається там, куди його поставила навігація).
  useEffect(() => {
    if (!opened || !focusTabOnOpen.current) return;
    focusTabOnOpen.current = false;
    aside.current?.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]')?.focus();
  }, [opened, tab]);

  // Макет: робоча область стискається на широкому екрані (див. `inspector.css`).
  useEffect(() => {
    if (!opened) return undefined;
    document.body.setAttribute('data-inspector-open', '');

    return () => {
      document.body.removeAttribute('data-inspector-open');
    };
  }, [opened]);

  // Свіжа перевірка (ручна «Validate») з проблемами відкриває Issues (макет `runValidate`); тиха — ні.
  // ✎ fx-issues-counters-1215: тост «Validate» — тут, з тієї самої моделі вже з результатом цієї перевірки (сторінка збільшує
  // `validatedSeq` після того, як результат ліг у `messages`), а не зі знімка до неї. Лінивий чанк (бюджет маршруту D-132).
  const lastSeq = useRef(validatedSeq);
  const sheetName = sheet?.name ?? '';
  useEffect(() => {
    if (validatedSeq === lastSeq.current) return;
    lastSeq.current = validatedSeq;
    if (totals.document > 0 && tab !== 'issues') open('issues', false);
    void import('../showValidationToast').then((module) => module.showValidationToast(summary, sheetName));
  }, [validatedSeq, totals.document]);

  // ✎ UAT 08.11: «!» біля підпису рядка відкриває Issues і ставить фокус на пункт цього рядка.
  const attentionFocus = useAttentionFocus();
  const pendingFocus = useRef<string | null>(null);
  const lastFocusSeq = useRef(attentionFocus?.seq ?? 0);
  useEffect(() => {
    if (attentionFocus === null || attentionFocus.seq === lastFocusSeq.current) return;
    lastFocusSeq.current = attentionFocus.seq;
    pendingFocus.current = attentionFocus.key;
    if (tab !== 'issues') open('issues', false);
  }, [attentionFocus?.seq]);
  useEffect(() => {
    const key = pendingFocus.current;
    if (key === null || tab !== 'issues') return;
    // By dataset, not a selector: the key is free text (row codes), and no escaping is needed.
    // ✎ D-584: пункт тримає ключі всіх своїх рядків (`data-issue-keys`), рядок закритого місяця — свій.
    const item = Array.from(
      aside.current?.querySelectorAll<HTMLElement>('[data-issue-keys], [data-inspector-attention]') ?? [],
    ).find(
      (candidate) =>
        (candidate.dataset['issueKeys'] ?? '').split('\n').includes(key) || candidate.dataset['inspectorAttention'] === key,
    );
    if (item === undefined) return;
    pendingFocus.current = null;
    item.scrollIntoView?.({ block: 'nearest' });
    item.focus();
  });

  const onKeyDown = (event: KeyboardEvent<HTMLElement>): void => {
    if (event.key === 'Escape') {
      event.stopPropagation();
      close(true);
    }
  };

  // ⛔ N3-02: комірка під курсором належить ДОКУМЕНТУ. Зміна документа (і закриття
  // сторінки) скидає її — інакше вкладки History/Info показували б комірку попереднього.
  useEffect(
    () => () => {
      clearInspectedCell();
      closeCellSplit();
    },
    [documentId],
  );

  const splitRequest = useCellSplitRequest();
  // ✎ (j): «Split <month>» of a PERMIT-SPLIT finding — the finding names the table, the row and the month column.
  const tablesRef = useRef(tables);
  tablesRef.current = tables;
  const onSplitIssue = useCallback(
    (finding: ValidationFindingDto) => {
      if (finding.ruleCode !== PermitSplitRule) return;
      const table = tablesRef.current.find((candidate) => candidate.tableDefId === finding.tableDefId);
      if (table === undefined || finding.rowKey === null || finding.columnCode === null) return;
      requestCellSplit({
        documentId,
        periodKey,
        tableInstanceId: table.tableInstanceId,
        tableDefId: table.tableDefId,
        sheetCopyId: table.sheetCopyId ?? null,
        rowKey: finding.rowKey,
        columnCode: finding.columnCode,
      });
    },
    [documentId, periodKey],
  );

  // ⛔ C1-02: корінь інспектора підписаний на комірку під курсором (`useInspectedCell` нижче), тож
  // рендериться на КОЖЕН рух курсора в сітці. Перелік (`IssuesPanel`, `memo`) від цього не має
  // перемальовуватися: колбек стабільний, а свіжі дії сторінки — через ref.
  const goLatest = useRef<(target: IssueTarget) => void>(() => undefined);
  goLatest.current = (target) => {
    switch (target.type) {
      case 'finding':
        onSelectFinding(target.finding);
        break;
      case 'cell':
        onRevealCell?.(target.tableInstanceId, target.rowKey, target.columnCode);
        break;
      case 'source':
        onOpenSource?.(target.documentId, target.periodKey);
        return;
      case 'sourceDocument':
        void onOpenSourceDocument?.(target.periodKey, target.templateCode).then(
          (found) => {
            if (!found) notifications.show({ color: 'statusWarning', message: t('document.calcIssues.hse400NotFound', { year: String(Math.trunc(target.periodKey / 100)) }) });
          },
          () => notifications.show({ color: 'statusError', message: t('document.calcIssues.hse400OpenFailed') }),
        );
        return;
    }
    if (window.matchMedia?.(NarrowQuery).matches === true) close(false);
  };
  const onGo = useCallback((target: IssueTarget) => goLatest.current(target), []);
  // ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-2): «Go to sheet» — пункт іншого аркуша без власної дії (перелік документа).
  const goSheetLatest = useRef<(key: string) => void>(() => undefined);
  goSheetLatest.current = (key) => {
    setSheetParam(key);
    if (window.matchMedia?.(NarrowQuery).matches === true) close(false);
  };
  const onGoSheet = useCallback((key: string) => goSheetLatest.current(key), []);
  const validateLatest = useRef(onValidate);
  validateLatest.current = onValidate;
  const onCheckNow = useCallback(() => validateLatest.current?.(), []);
  const revealLatest = useRef(onRevealCell);
  revealLatest.current = onRevealCell;
  const onTechnicalCell = useCallback(
    (tableInstanceId: number, rowKey: string, columnCode: string | null) => revealLatest.current?.(tableInstanceId, rowKey, columnCode),
    [],
  );
  const technical = useMemo(
    () =>
      canViewCalculation
        ? { documentId, userId, tables, onOpenCell: onTechnicalCell, onOpenSourceDocument, onOpenSource }
        : undefined,
    [canViewCalculation, documentId, userId, tables, onTechnicalCell, onOpenSourceDocument, onOpenSource],
  );

  // ✎ LAND-YEAR L7b: документ «рік» — «Year 2026» замість місяця-якоря («January 2026» читалося як «показано січень»).
  const periodLabel = yearLayout ? yearLabel(periodKey) : formatPeriodKey(periodKey) || String(periodKey);
  const single = issues.items.every((item) => issueOnSheet(item, activeSheetKey));

  const cell = useInspectedCell();
  const cellTable =
    cell === null || cell.periodKey !== periodKey
      ? undefined
      : tables.find((table) => table.tableInstanceId === cell.tableInstanceId);
  // ⛔ Комірка іншого документа, періоду чи таблиці, якої тут немає, — не ця комірка.
  const shownCell = cellTable === undefined ? null : cell;
  // ✎ UAT 08.11 (d5) / DOCUX 27.11: «<рядок, як у рядку формули> · Column: <назва>».
  const shownAddress =
    shownCell === null
      ? ''
      : addressChip(
          shownCell.rowKey,
          `${t('inspector.info.column')}: ${shownCell.columnHeader.length > 0 ? shownCell.columnHeader : shownCell.columnCode}`,
          shownCell.rowLabel,
        );

  // Комірки немає - режим «This cell» неможливий: перемикач повертається на журнал аркуша і лишається узгодженим,
  // а наступний вибір комірки його сам НЕ вмикає (вміст не підміняється без дії людини).
  useEffect(() => {
    if (shownCell === null && historyMode === 'cell') setHistoryMode('sheet');
  }, [shownCell, historyMode]);

  // ✎ D-584: вкладки повідомлень немає, поки повідомлень немає (порожньої вкладки людина не бачить).
  const showMessages = noticeCount > 0 || tab === 'status';

  return (
    <>
      <InspectorTriggers
        totals={totals}
        // ✎ submitted-months AC-4: таблиць документа ще немає — «0 on this sheet · 33 in document» було б неправдою.
        loading={tables.length === 0}
        checked={issues.checked}
        single={single}
        tab={tab}
        issuesButton={issuesButton}
        onIssues={() => toggle('issues')}
        onHistory={() => toggle('history')}
        extra={extraTriggers}
      />

      {splitRequest !== null && splitRequest.documentId === documentId && (
        <Suspense fallback={null}>
          <CellSplitDialogHost target={splitRequest} />
        </Suspense>
      )}

      {opened && (
        <aside ref={aside} className="ecr-insp" aria-label={t('inspector.title')} onKeyDown={onKeyDown} data-inspector={tab}>
          {/* ✎ AC-0: ширину інспектора тягнуть за лівий край (і стрілками); запам'ятовується. */}
          <InspectorResizeHandle />
          <div className="ecr-insp-head">
            <h2>
              {t('inspector.title')}
              {/* ✎ UAT 08.11 (d5): шапка називає період, ЗА ЯКИЙ показано все нижче, — той самий `periodKey`, що й
                  сітка й перевірка; комірка іншого періоду тут не показується (`shownCell`). */}
              <span className="ecr-insp-chip" data-inspector-period={periodKey}>
                {periodLabel}
              </span>
              {shownCell !== null && (
                // ✎ UAT 08.11 (d5): чип показував «rowKey · columnCode», а в місячних таблицях код колонки — назва
                // місяця («August»), і чип поруч із заголовком читався як період. Тепер — «Column: <назва>».
                <span
                  className="ecr-insp-chip"
                  data-inspector-address=""
                  data-inspector-column={shownCell.columnCode}
                  // ✎ DOCUX: підказка — та сама людська адреса (чип обрізається «…»); технічна — в Info.
                  title={shownAddress}
                >
                  {shownAddress}
                </span>
              )}
            </h2>
            <ActionIcon size="sm" variant="subtle" color="gray" aria-label={t('inspector.close')} title={t('inspector.close')} onClick={() => close(true)}>
              <Glyph d="M6 6l12 12M18 6L6 18" />
            </ActionIcon>
          </div>

          <Tabs
            className="ecr-insp-tabs"
            value={tab}
            onChange={(value) => {
              const next = asTab(value);
              if (next !== null) setPanel(next);
            }}
            keepMounted={false}
          >
            <Tabs.List aria-label={t('inspector.tabsLabel')}>
              <Tabs.Tab value="issues">
                <Group gap="xs" wrap="nowrap">
                  {t('inspector.tabIssues')}
                  {totals.document > 0 && (
                    <Badge size="xs" variant="light" color={totals.documentErrors > 0 ? 'statusError' : 'statusWarning'} data-inspector-count="">
                      {totals.document}
                    </Badge>
                  )}
                </Group>
              </Tabs.Tab>
              <Tabs.Tab value="history">{t('inspector.tabHistory')}</Tabs.Tab>
              <Tabs.Tab value="info">{t('inspector.tabInfo')}</Tabs.Tab>
              {showMessages && (
                <Tabs.Tab value="status">
                  <Group gap="xs" wrap="nowrap">
                    {t('inspector.tabStatus')}
                    {noticeCount > 0 && (
                      <Badge size="xs" variant="light" color="gray" data-inspector-status-count="">
                        {noticeCount}
                      </Badge>
                    )}
                  </Group>
                </Tabs.Tab>
              )}
            </Tabs.List>

            <Tabs.Panel value="issues" className="ecr-insp-body">
              <IssuesPanel
                issues={issues}
                totals={totals}
                activeSheet={activeSheetKey}
                activeSheetName={sheet?.name ?? ''}
                onGo={onGo}
                onGoSheet={onGoSheet}
                onSplit={onSplitIssue}
                recalc={recalcAction}
                onValidate={onValidate === undefined ? undefined : onCheckNow}
                checkedPeriod={periodLabel}
                checkedAt={checkedAt}
                lockedSheet={activeSheetKey !== null && (issues.lockedSheets?.has(activeSheetKey) ?? false)}
                technical={technical}
              />
              <LockedSection locked={locked} tables={tables} documentId={documentId} onSelect={onSelectFinding} />
            </Tabs.Panel>
            <Tabs.Panel value="history" className="ecr-insp-body">
              <HistoryTab
                documentId={documentId}
                periodKey={periodKey}
                periodLabel={periodLabel}
                yearLayout={yearLayout}
                cell={shownCell}
                sheet={sheet}
                mode={historyMode}
                onModeChange={setHistoryMode}
                onOpenCell={onOpenCell}
              />
            </Tabs.Panel>
            {showMessages && (
              <Tabs.Panel value="status" className="ecr-insp-body" p="sm">
                <NoticeList />
              </Tabs.Panel>
            )}
            <Tabs.Panel value="info" className="ecr-insp-body">
              <InfoTab
                documentId={documentId}
                periodKey={periodKey}
                cell={shownCell}
                table={cellTable}
                {...(yearLayout ? { year: { messages } } : {})}
              />
            </Tabs.Panel>
          </Tabs>
        </aside>
      )}
    </>
  );
}

/** Кнопки над сітками: «3 on this sheet · 12 in document» і «History» (макет: `#doc-issues-btn`, `#doc-history-btn`). */
function InspectorTriggers({
  loading,
  totals: allTotals,
  checked: allChecked,
  single,
  tab,
  issuesButton,
  onIssues,
  onHistory,
  extra,
}: {
  loading: boolean;
  totals: IssueTotals;
  checked: boolean;
  single: boolean;
  tab: InspectorTab | null;
  issuesButton: RefObject<HTMLButtonElement | null>;
  onIssues: () => void;
  onHistory: () => void;
  extra?: ReactNode;
}): JSX.Element {
  // ✎ D-584: «0» поруч із проблемою деінде в документі не буває — кнопка рахує ВСІ проблеми документа.
  // ✎ submitted-months AC-4: документ ще вантажиться — нейтральне «Issues» без чисел і без «No issues».
  const totals: IssueTotals = loading ? { sheet: 0, document: 0, sheetErrors: 0, documentErrors: 0 } : allTotals;
  const checked = loading ? false : allChecked;
  const tone = totals.document === 0 ? 'gray' : totals.documentErrors > 0 ? 'statusError' : 'statusWarning';
  const label = triggerLabel(totals, checked, single);
  // ✎ doc-header-redesign: кнопки — у ряду «Next step» шапки (місце сталої ширини), без окремого рядка над сіткою.
  const slot = useHeadSlot('inspector');
  // ✎ fx-sheet-header-ui: «Discussion · History» — у своєму місці ПІД кнопками дій (праворуч); Issues лишається в ряду з діями.
  const belowSlot = useHeadSlot('inspectorBelow');
  const split = slot !== null && belowSlot !== null;

  const issuesButtonElement = (
    <Button
      ref={issuesButton}
      size="xs"
      variant={tab === 'issues' ? 'light' : 'subtle'}
      color={tone}
      // CL-15 (B-1): нейтральний стан — токен теми `dimmed` (контраст ≥ 4,5:1 в обох темах), не `gray.6`.
      {...(tone === 'gray' ? { c: 'dimmed' } : {})}
      aria-pressed={tab === 'issues'}
      title={
        totals.document === 0 && !checked
          ? t('inspector.notValidatedTitle')
          : t('inspector.issues.triggerTitle', { sheet: totals.sheet, document: totals.document })
      }
      leftSection={
        <Glyph
          d={
            totals.document === 0 && checked
              ? 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18zM8 12.5l3 3 5-6'
              : 'M12 4l9 16H3zM12 10v4M12 17v.5'
          }
        />
      }
      onClick={onIssues}
      data-inspector-issues={totals.document === 0 && !checked ? 'none' : String(totals.document)}
      data-inspector-issues-sheet={totals.sheet}
    >
      {label}
    </Button>
  );

  const secondary = (
    <>
      {extra}
      <ActionIcon
        size="sm"
        variant={tab === 'history' ? 'light' : 'subtle'}
        color="gray"
        aria-pressed={tab === 'history'}
        aria-label={t('inspector.historyButton')}
        title={t('inspector.historyButton')}
        onClick={onHistory}
      >
        <Glyph d="M3.5 12a8.5 8.5 0 1 0 2.8-6.3M3 4v5h5M12 8v4l3 2" />
      </ActionIcon>
    </>
  );

  if (!split) {
    // Місць шапки немає (окремий рендер, чанк шапки ще вантажиться) — усе разом, як було.
    const group = (
      <Group gap="xs" justify="flex-end" wrap="nowrap" data-inspector-triggers="">
        {issuesButtonElement}
        {secondary}
      </Group>
    );

    return slot === null ? group : createPortal(group, slot);
  }

  return (
    <>
      {createPortal(
        <Group gap="xs" justify="flex-end" wrap="nowrap" data-inspector-triggers="">
          {issuesButtonElement}
        </Group>,
        slot,
      )}
      {createPortal(
        <Group gap="xs" justify="flex-end" wrap="nowrap" data-inspector-triggers="" data-inspector-row="below">
          {secondary}
        </Group>,
        belowSlot,
      )}
    </>
  );
}

/**
 * ✎ 12.11 (людина): закриті місяці — по рядку, назвою рядка й місяців; клік веде в рядок; «Reopen …» — лише з правом.
 * ✎ D-584: це не проблема, яку можна виправити в комірці, — довідка ПІД переліком, у лічильник не йде.
 */
function LockedSection({
  locked,
  tables,
  documentId,
  onSelect,
}: {
  locked: readonly TableAttention[];
  tables: readonly DocumentTableDto[];
  documentId: number;
  onSelect: (finding: ValidationFindingDto) => void;
}): JSX.Element | null {
  if (locked.length === 0) return null;
  const titleOf = (tableInstanceId: number): string => {
    const table = tables.find((candidate) => candidate.tableInstanceId === tableInstanceId);
    return table === undefined ? '' : tableTitleOf(table);
  };

  return (
    <section aria-label={t('inspector.issues.lockedTitle')} data-inspector-attention-list="">
      <h3 className="ecr-insp-group">
        <span>{t('inspector.issues.lockedTitle')}</span>
      </h3>
      {locked.map((table) =>
        table.lockedRows !== undefined && table.lockedRows.length > 0 ? (
          <LockedRows
            key={`${String(table.tableInstanceId)}:locked`}
            documentId={documentId}
            tableDefId={table.tableDefId ?? tables.find((candidate) => candidate.tableInstanceId === table.tableInstanceId)?.tableDefId}
            rows={table.lockedRows}
            onSelect={onSelect}
          />
        ) : table.lockedMonths === null ? null : (
          <div key={`${String(table.tableInstanceId)}:locked`} className="ecr-insp-issue" data-inspector-locked={table.tableInstanceId}>
            <span className="ecr-insp-sev">
              <Glyph size={16} d="M7 11V8a5 5 0 0 1 10 0v3M5 11h14v10H5z" />
            </span>
            <span>{t('inspector.attention.lockedMonths', { table: titleOf(table.tableInstanceId), months: table.lockedMonths })}</span>
          </div>
        ),
      )}
    </section>
  );
}

/**
 * Вікно історії однієї комірки: останні 12 місяців. ⚠ Сервер дозволяє для
 * адреси однієї комірки до 396 діб (`GetCellChangesHandler.MaxCellWindow`);
 * 365 + день «до» включно — з запасом.
 */
function historyWindow(): { from: string; to: string } {
  const today = new Date();
  const from = new Date(today.getFullYear() - 1, today.getMonth(), today.getDate());

  return { from: formatDateOnly(from), to: formatDateOnly(today) };
}

export type HistoryMode = 'sheet' | 'cell';

/**
 * Вкладка History: ДВА явні режими - журнал аркуша («Sheet log») і історія вибраної комірки («This cell»).
 *
 * ⛔ Вибір комірки НЕ підміняє вміст мовчки: режим змінює лише людина перемикачем. «This cell» вимкнений, поки комірки
 * немає; зняття вибору в режимі комірки повертає на журнал аркуша (стан перемикача лишається узгодженим).
 * Заголовок щоразу називає, ЧИЮ історію видно (аркуш і період або комірка і колонка).
 */
function HistoryTab({
  documentId,
  periodKey,
  periodLabel,
  yearLayout,
  cell,
  sheet,
  mode,
  onModeChange,
  onOpenCell,
}: {
  documentId: number;
  periodKey: number;
  periodLabel: string;
  yearLayout: boolean;
  cell: InspectedCell | null;
  sheet: InspectorSheet | null;
  mode: HistoryMode;
  onModeChange: (mode: HistoryMode) => void;
  onOpenCell: ((target: SheetLogTarget) => void) | undefined;
}): JSX.Element {
  const effective: HistoryMode = mode === 'cell' && cell !== null ? 'cell' : 'sheet';
  const period = periodLabel;
  const scope =
    effective === 'cell' && cell !== null
      ? t('inspector.history.scopeCell', {
          cell: addressChip(cell.rowKey, cell.columnCode, cell.rowLabel),
          column: cell.columnHeader.length > 0 ? cell.columnHeader : cell.columnCode,
        })
      : t('inspector.history.scopeSheet', { sheet: sheet?.name ?? '—', period });

  return (
    <div data-inspector-history-mode={effective}>
      <Box px="sm" pt="xs" pb="xs" className="ecr-insp-scope">
        <SegmentedControl
          size="xs"
          fullWidth
          aria-label={t('inspector.history.modeLabel')}
          value={effective}
          onChange={(value) => onModeChange(value === 'cell' ? 'cell' : 'sheet')}
          data={[
            { value: 'sheet', label: t('inspector.history.modeSheet') },
            { value: 'cell', label: t('inspector.history.modeCell'), disabled: cell === null },
          ]}
        />
        <Text size="xs" c="dimmed" mt="xs" role="status" data-inspector-scope="">
          {scope}
        </Text>
        {effective === 'sheet' && cell === null && (
          <Text size="xs" c="dimmed" data-inspector-select-hint="">
            {t('inspector.sheetHistoryHint')}
          </Text>
        )}
      </Box>

      {effective === 'cell' ? (
        <CellHistory documentId={documentId} periodKey={periodKey} cell={cell} />
      ) : (
        <SheetLog documentId={documentId} periodKey={periodKey} sheet={sheet} onOpenCell={onOpenCell} year={yearLayout} />
      )}
    </div>
  );
}

function CellHistory({
  documentId,
  periodKey,
  cell,
}: {
  documentId: number;
  periodKey: number;
  cell: InspectedCell | null;
}): JSX.Element {
  const window12 = useMemo(historyWindow, []);
  const history = useCellChanges(
    {
      ...window12,
      documentId,
      rowKey: cell?.rowKey ?? null,
      columnDefId: cell?.columnDefId ?? null,
      // AN-98: період іде в запит — сервер віддає 50 НАЙНОВІШИХ змін саме цього періоду, а не 50 найстаріших
      // за рік по всіх періодах, з яких клієнт лишав кілька.
      periodKey,
      limit: 50,
    },
    cell !== null,
  );

  if (cell === null) {
    return <Empty title={t('inspector.noCellTitle')} hint={t('inspector.noCellHint')} />;
  }

  if (history.error !== null) {
    return (
      <Box p="sm">
        <ErrorAlert error={history.error} onRetry={() => void history.refetch()} />
      </Box>
    );
  }

  if (history.data === undefined) {
    return (
      <Text size="sm" c="dimmed" p="sm" role="status">
        {t('inspector.loading')}
      </Text>
    );
  }

  const { items, ownerPeriod } = cellHistoryItems(history.data.items, periodKey);

  if (items.length === 0) {
    return <Empty title={t('inspector.noHistoryTitle')} hint={t('inspector.noHistoryHint')} />;
  }

  return (
    <>
      {/* Q-17: зміни прийшли з періоду-власника — назвати його, щоб «змінено в січні» не читалося як чужий місяць.
          ✎ B178: лише для НЕмісячного значення (якір року, L7c). Місячна колонка (`ownerPeriodKey` задано) належить
          своєму місяцю — історія з її періоду не «спільна для всіх місяців року»; список той самий, примітки немає. */}
      {ownerPeriod !== null && (cell.ownerPeriodKey ?? null) === null && (
        <Text size="xs" c="dimmed" px="sm" pt="xs" data-inspector-owner-period={ownerPeriod}>
          {t('inspector.history.ownerPeriodNote', { period: formatPeriodKey(ownerPeriod) || String(ownerPeriod) })}
        </Text>
      )}
      <div role="list" data-inspector-history="">
        {items.map((change) => (
          <div key={`${change.changedAt}:${String(change.changedByUserId)}:${change.newValue ?? ''}`} role="listitem" className="ecr-insp-hist">
            <Group justify="space-between" gap="xs" wrap="nowrap">
              {/* AN-115: правка й імпорт — ім'я людини; перерахунок/інтеграція/міграція — «Система». */}
              {/* ✎ D-461: та сама підказка, що й у журналі: для системної зміни — хто її запустив. */}
              <Text size="sm" fw={500} data-inspector-author="" title={cellAuthorHint(change)}>
                {cellAuthorName({
                  ...change,
                  changedByDisplayName:
                    change.changedByDisplayName ?? t('inspector.unknownAuthor', { id: change.changedByUserId }),
                })}
              </Text>
              <Text size="xs" c="dimmed">
                <Timestamp value={change.changedAt} />
              </Text>
            </Group>
            <div className="ecr-insp-diff">
              <span className="ecr-insp-diff-label">{t('inspector.diffWas')}</span>
              {/* ✎ integ-issues-source-this-sheet AC-4: довідникова колонка — назва запису (як у комірці й журналі аркуша), сирий
                  id — лише в підказці (технічні деталі). */}
              {change.oldValue === null ? (
                <Text span c="dimmed">—</Text>
              ) : (
                <s title={change.oldValue}>
                  {auditValueText(change.oldValue, change.columnDataType, change.columnScale, change.oldValueLabelL10n)}
                </s>
              )}
              <Glyph size={14} d="M5 12h14M13 6l6 6-6 6" />
              <span className="ecr-insp-diff-label">{t('inspector.diffNow')}</span>
              <span title={change.newValue ?? undefined}>
                {change.newValue === null ? '—' : auditValueText(change.newValue, change.columnDataType, change.columnScale, change.newValueLabelL10n)}
              </span>
            </div>
            <Group gap="xs">
              <Badge size="xs" variant="default" radius="sm" tt="none">
                {`${t('audit.origin')}: ${change.origin}`}
              </Badge>
              {change.isLateEdit && (
                <Badge size="xs" variant="light" color="statusWarning" radius="sm" tt="none">
                  {t('inspector.lateEdit')}
                </Badge>
              )}
            </Group>
            {/* ✎ D-461: причина ручного значення замість формули — словами під походженням. */}
            <HistoryReason reason={change.reason} />
          </div>
        ))}
      </div>
    </>
  );
}

/**
 * Зміни комірки, які показує History, і період-власник, якщо вони прийшли НЕ з періоду перегляду.
 *
 * ⚠ Журнал адресує комірку ДОКУМЕНТА; звітний період — окрема вісь (`R-A6`). Сервер фільтрує за `periodKey`, а для
 * таблиці «місяці в колонках» (Q-17) читає період-ВЛАСНИК колонки (не-місячна — якір року): саме туди PATCH пише
 * правку. Тоді вся сторінка — з одного чужого періоду, і її показано з приміткою. Змішана сторінка (сервер без
 * маршрутизації) — страхувальний другий рубіж, як і раніше: лише період перегляду.
 */
function cellHistoryItems<T extends { readonly periodKey: number }>(
  all: readonly T[],
  periodKey: number,
): { items: T[]; ownerPeriod: number | null } {
  const periods = new Set(all.map((change) => change.periodKey));
  const [only] = periods;
  const ownerPeriod = periods.size === 1 && only !== undefined && only !== periodKey ? only : null;
  const shown = ownerPeriod ?? periodKey;

  return { items: all.filter((change) => change.periodKey === shown), ownerPeriod };
}

/** ✎ D-461: «Причина: …» рядка історії комірки; без причини — нічого (`cellChangeReasonText`). */
function HistoryReason({ reason }: { readonly reason: string | null | undefined }): JSX.Element | null {
  const text = cellChangeReasonText(reason);
  if (text === null) return null;

  return (
    <Text size="xs" c="dimmed" style={{ whiteSpace: 'pre-line', overflowWrap: 'anywhere' }} data-inspector-reason="">
      {`${t('audit.reason')}: ${text}`}
    </Text>
  );
}

function InfoTab({
  documentId,
  periodKey,
  cell,
  table,
  year,
}: {
  documentId: number;
  periodKey: number;
  cell: InspectedCell | null;
  table: DocumentTableDto | undefined;
  /**
   * ✎ LAND-YEAR L7a (п. 7 плану): документ «рік» — `messages` річного результату перевірки (`null` — не перевіряли).
   * Не задано — копія на місяць: стан таблиці за період перегляду, як і раніше.
   */
  year?: { readonly messages: readonly ValidationFindingDto[] | null };
}): JSX.Element {
  // ⚠ Той самий ключ запиту, що в `SheetFillSummary`: зайвого запиту немає.
  const status = useTableStatus(documentId, periodKey);
  // ✎ DOCUX: «Calculated by» / «Read by» — походження колонки зі зрізу (контракт doc-ux-server, D-577).
  const provenance = provenanceFrom(cell?.provenance);

  if (cell === null || table === undefined) {
    return <Empty title={t('inspector.noCellTitle')} hint={t('inspector.noCellHint')} />;
  }

  // ✎ LAND-YEAR L7a: рік — зауваження таблиці за ВСІ місяці (агрегат річного результату, той самий, що в Issues), а не
  // лише прогону якоря з `tables/status`; `null` — не перевіряли (`—`).
  const tableStatus = year === undefined ? status.data?.find((row) => row.tableDefId === table.tableDefId) : yearTableIssues(year.messages, table.tableDefId);

  // ✎ DOCUX (живий прохід 27.11): рядок — тим самим підписом, що в рядку формули й чипі адреси («Row 18»); технічний ключ
  // («p1-T3_00-0018 · Land_TypeFuel») — лише останнім рядком «Technical address», моноширинним, для підтримки.
  const items: KeyValueItem[] = [
    { label: t('inspector.info.row'), value: atLineStart(cell.rowLabel) },
    {
      label: t('inspector.info.column'),
      value: cell.unitSymbol === null ? cell.columnHeader : `${cell.columnHeader}, ${cell.unitSymbol}`,
    },
    {
      label: t('inspector.info.type'),
      value: cell.scale === null ? cell.dataType : `${cell.dataType} (${String(cell.scale)})`,
      mono: true,
    },
    {
      label: t('inspector.info.input'),
      value: cell.isCalculated
        ? t('inspector.info.inputCalculated')
        : cell.isReadOnly
          ? t('inspector.info.inputReadOnly')
          : t('inspector.info.inputManual'),
    },
    ...provenanceLines(provenance).map((line) => ({ label: line.label, value: line.value })),
    // ✎ DOCUX: довідникова комірка — назва запису, як у самій комірці; id запису — поруч, для підтримки («Diesel (id 37)»).
    cell.valueLabel == null
      ? { label: t('inspector.info.value'), value: cell.value.length === 0 ? null : cell.value, mono: true }
      : { label: t('inspector.info.value'), value: t('inspector.info.valueWithId', { label: cell.valueLabel, id: cell.value }) },
    // ✎ LAND-YEAR L7a: рік — ЧИЯ комірка: місячна колонка належить своєму місяцю, решта — році (якорю, річний агрегат).
    ...(year === undefined
      ? []
      : [
          {
            label: t('inspector.info.period'),
            value: cell.ownerPeriodKey == null ? yearLabel(periodKey) : formatPeriodKey(cell.ownerPeriodKey) || String(cell.ownerPeriodKey),
          },
        ]),
    { label: t('inspector.info.table'), value: tableTitleOf(table) },
    {
      label: t('inspector.info.tableIssues'),
      // ⛔ `null` — «не перевіряли»/«приховано», і це «—», а не 0.
      value: t('inspector.info.tableIssuesValue', {
        errors: countOrDash(tableStatus?.errorCount),
        warnings: countOrDash(tableStatus?.warningCount),
      }),
    },
    { label: t('inspector.info.technicalAddress'), value: `${cell.rowKey} · ${cell.columnCode}`, mono: true },
  ];

  return (
    <Box p="sm" data-inspector-info="">
      <KeyValue items={items} />
      <Suspense fallback={null}>
        <RowCalculationSection
          row={{ documentId, periodKey: cell.ownerPeriodKey ?? periodKey, tableInstanceId: cell.tableInstanceId, rowKey: cell.rowKey }}
        />
      </Suspense>
      <Suspense fallback={null}>
        <RowPermitSection
          documentId={documentId}
          periodKey={periodKey}
          tableDefId={table.tableDefId}
          sheetCopyId={table.sheetCopyId ?? null}
          cell={cell}
        />
      </Suspense>
      <Suspense fallback={null}>
        <CellSourceSection
          cell={{
            documentId,
            tableInstanceId: cell.tableInstanceId,
            rowKey: cell.rowKey,
            columnDefId: cell.columnDefId,
          }}
        />
      </Suspense>
    </Box>
  );
}

/** ✎ LAND-YEAR L7a: помилки й попередження таблиці в річному результаті перевірки; `null` — не перевіряли. */
function yearTableIssues(
  messages: readonly ValidationFindingDto[] | null,
  tableDefId: number,
): { errorCount: number | null; warningCount: number | null } {
  if (messages === null) return { errorCount: null, warningCount: null };
  const own = messages.filter((message) => message.tableDefId === tableDefId);

  return {
    errorCount: own.filter((message) => message.severity === 'Error').length,
    warningCount: own.filter((message) => message.severity === 'Warning').length,
  };
}

function Empty({ title, hint }: { title: string; hint: string }): JSX.Element {
  return (
    <div className="ecr-insp-empty">
      <b>{title}</b>
      <span>{hint}</span>
    </div>
  );
}

/** Лінійна піктограма макета (`kit.js` `E.icon`); декоративна — підпис дає кнопка. */
function Glyph({ d, size = 16 }: { d: string; size?: number }): JSX.Element {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={d} />
    </svg>
  );
}
