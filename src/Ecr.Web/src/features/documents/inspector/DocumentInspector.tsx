import { Suspense, useCallback, useEffect, useMemo, useRef, useState, type JSX, type KeyboardEvent, type ReactNode, type RefObject } from 'react';
import { ActionIcon, Badge, Box, Button, Group, SegmentedControl, Tabs, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { useCellChanges } from '@/features/audit/api';
import { cellAuthorHint, cellAuthorName } from '@/features/audit/authorOptions';
import { cellChangeReasonText } from '@/features/audit/cellChangeReason';
import { originLabel } from '@/features/audit/CellChangesTable';
import { useTableStatus } from '@/features/documents/api';
import { attentionForPeriod, useAttentionFocus, useTableAttention, type TableAttention } from '@/features/grid/rowAttentionStore';
import { formatDateOnly } from '@/shared/format/dateOnly';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { periodOfTable, type PageTable } from '@/features/documents/tablesByMonth';
import { yearLabel } from '@/features/documents/yearLayout';
import { t } from '@/shared/i18n';
import { keptRead } from '@/shared/ui/keptRead';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TruncatedListNote } from '@/shared/ui/TruncatedListNote';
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
import { headSlotRef, useHeaderRow, useHeadSlot } from '../header/headSlots';
import { provenanceFrom, provenanceLines } from './cellProvenance';
import { NoticeList, useNoticeCount } from '../notices/NoticeLine';
import { useStatusRequests, type InspectorRequest } from '../notices/useOpenStatus';
import type { MonthUnmatchedRows } from '../useUnmatchedRows';
import { issueErrorsKey } from '../issues/issueErrorsKey';
import { useQueryClient } from '@tanstack/react-query';
import { useTabStrip } from '@/shared/ui/useTabStrip';
import { auditValueText } from '@/features/audit/auditValue';
import { issueOnSheet, issueSummary, issueTotals, type IssueTarget, type IssueTotals } from '../issues/documentIssuesModel';
import { IssuesPanel, PermitSplitRule, triggerLabel } from '../issues/IssuesPanel';
import { useIssueRecalcAction } from '../issues/issueRecalcAction';
import { useIssueReopenAction } from '../issues/issueReopenAction';
import { useDocumentIssues } from '../issues/useDocumentIssues';
import type { SavedCell } from '../issues/savedEdits';
import { useSilentRevalidation } from '../issues/useSilentRevalidation';
import { FloatingNotLoaded, type NotLoadedProps, PanelNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

export type { InspectorSheet, SheetLogTarget } from './SheetLog';
export { IssuesPageSize, PermitSplitRule } from '../issues/IssuesPanel';

/** Feature (j): the permit history of a row / the parts of a split month in Info — lazy (`D-132`). */
const RowPermitSection = lazyPart(async () => ({
  default: (await import('@/features/permits/history/RowPermitSection')).RowPermitSection,
}), PanelNotLoaded);

function SplitNotLoaded({ onRetry, again = false }: NotLoadedProps<unknown>): JSX.Element {
  return <FloatingNotLoaded onRetry={onRetry} reload={again} onClose={closeCellSplit} />;
}

/** Feature (j): the split dialog — loaded only when someone asks to split a month. */
const CellSplitDialogHost = lazyPart(async () => ({
  default: (await import('@/features/permits/history/CellSplitDialogHost')).CellSplitDialogHost,
}), SplitNotLoaded);

/**
 * D-463 "Where this value comes from" — lazy chunk (`D-132`): the section is seen only in the Info tab and only for a cell
 * fed by a PI mapping; other cells do not pay a single byte of the bundle.
 */
const CellSourceSection = lazyPart(async () => ({
  default: (await import('@/features/piData/CellSourceSection')).CellSourceSection,
}), PanelNotLoaded);

/** ✎ R3 F2 (AC-8): «counted by / not counted by» of the row — lazy chunk, only in Info for a chosen cell. */
const RowCalculationSection = lazyPart(async () => ({
  default: (await import('./RowCalculationSection')).RowCalculationSection,
}), PanelNotLoaded);

/**
 * Document inspector on the right: Issues / History / Info / Messages tabs (`UI-25`).
 *
 * Layout: `docs/design/hybrid/screen-document.js` (`#doc-insp`, `renderInspector`,
 * `openInspector`/`closeInspector`), KIT.md §4 (`.aside` 320px, CLOSED by
 * default). Behaviour — `DIRECTIVE-15-FRONTEND.md`, `D15-16`.
 *
 * ⛔ Not `DetailDrawer`: Mantine `Drawer` hard-wires `role="dialog"`/`aria-modal`,
 * while the inspector is a non-modal column next to the grid (rule `L2`:
 * closed — `queryByRole('complementary') === null`, open — `<aside>`).
 * State lives in `?panel=issues|history|info|status`, so an open inspector
 * survives a reload and can be shared as a link.
 *
 * ⛔ Focus: opening puts it on the active tab, closing (`Esc` or the
 * cross) returns it to whoever opened it (the "K issues", "History",
 * "Validate" button); if that is no longer in the DOM — to the issues button.
 *
 * ✎ D-584 (human 28.11): Issues — ONE document problem model (`useDocumentIssues`): validation, empty required
 * cells, calculation problems, rows with a lost reference. The button above the grid, the tab badge and the list count the
 * same thing. The `status` tab holds only service messages ("Messages"); it is absent while there are none.
 */
// ✎ DOCUX L7: `status` — service messages of the document screen (the row above the grid shows only the most important).
export type InspectorTab = 'issues' | 'history' | 'info' | 'status';

const Tabs3: readonly InspectorTab[] = ['issues', 'history', 'info', 'status'];

/** Layout: at ≤ 1180px the inspector is a layer over the grid and closes after navigation. */
const NarrowQuery = '(max-width: 1180px)';

const PanelParam = 'panel';

function asTab(value: string | null): InspectorTab | null {
  return Tabs3.includes(value as InspectorTab) ? (value as InspectorTab) : null;
}

export interface DocumentInspectorProps {
  readonly documentId: number;
  readonly periodKey: number;
  /**
   * ✎ LAND-YEAR L7b: a "year" document (`YearWithMonthColumns`): the header and Issues name the year, each issue — its own
   * month (`periodKey` of the run from `GET validation?year=true`), the sheet log — all months with a mark, Info — the owner month
   * of the cell and the table issues for the year. Not set — a per-month copy, everything as before.
   */
  readonly yearLayout?: boolean;
  /** Document structure from `GET …/tables` — ONLY tables visible to the person. */
  readonly tables: readonly PageTable[];
  /** Issues of the last validation; `null` — not validated. */
  readonly messages: readonly ValidationFindingDto[] | null;
  /** Navigate to the issue address (`FR-5.6`) — the same action as on the page. */
  readonly onSelectFinding: (finding: ValidationFindingDto) => void;
  /**
   * Counter of fresh validations: as soon as it grows and there are issues, Issues
   * opens itself (layout: `runValidate` → `openInspector('issues')`).
   */
  readonly validatedSeq?: number | undefined;
  /**
   * ✎ TC: extra buttons of the same row, between "Issues" and "History" (the "Discussion" button of the table chat,
   * mockup order Issues · Discussion · History). The inspector does not know what they are.
   */
  readonly extraTriggers?: ReactNode;
  /** Active sheet of the page: its log is shown by History without a selected cell; `null` - no sheet. */
  readonly sheet?: InspectorSheet | null | undefined;
  /** ✎ D-584: key of the active sheet tab (`?sheet=`) and its copy — "This sheet" in Issues. */
  readonly activeSheetKey?: string | null | undefined;
  readonly activeCopyId?: number | null | undefined;
  /** Navigate to a cell from a sheet log row (same path as for issues). */
  readonly onOpenCell?: ((target: SheetLogTarget) => void) | undefined;
  /**
   * ✎ UAT 08.11: when the shown validation ran — known only for a run in this tab (the server does not return the time
   * of the saved result); `null` — unknown.
   */
  readonly checkedAt?: Date | null | undefined;
  /**
   * ✎ D-584: calculation problems (months; originals and the open copy) — Issues items. Not set — none.
   */
  readonly calcIssues?: readonly MonthUnmatchedRows[] | undefined;
  /** Sheet states of the page month: missing inputs of a submitted sheet are not issues. */
  readonly sheetStates?: Readonly<Record<string, string>> | undefined;
  /** ✎ D-584: navigate to a table row/cell (calculation reasons, required cells). */
  readonly onRevealCell?: ((tableInstanceId: number, rowKey: string, columnCode: string | null, month?: number) => void) | undefined;
  /**
   * "Open HSE400" of the month — the source template document (`templateCode` from the server; `null` — any document source);
   * `false` — document not found.
   */
  readonly onOpenSourceDocument?: ((periodKey: number, templateCode: string | null) => Promise<boolean>) | undefined;
  /** Open the source document (HSE400 source reasons). */
  readonly onOpenSource?: ((documentId: number, periodKey: number) => void) | undefined;
  /** "Check document" in Issues (the same action as "Validate"). */
  readonly onValidate?: (() => void) | undefined;
  /** ✎ D-584: silent validation after saving (no toast); not set — disabled. */
  readonly onRevalidate?: ((cells: readonly SavedCell[]) => Promise<void>) | undefined;

  /** Technical calculation details (`Calculation.View` right). */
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
  sheetStates,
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
  // ✎ issue-recalc-action: the recalculation action of the page action row (snapshot is stable — IssuesPanel is in memo).
  const recalcAction = useIssueRecalcAction();
  const reopenAction = useIssueReopenAction();
  const waitingContext = useMemo(() => ({ documentId, periodKey, tables }), [documentId, periodKey, tables]);
  const noticeCount = useNoticeCount();
  const tabStrip = useRef<HTMLDivElement>(null);
  const [historyMode, setHistoryMode] = useState<HistoryMode>('sheet');
  const tab = asTab(panel);
  const opened = tab !== null;

  const issuesButton = useRef<HTMLButtonElement>(null);
  const opener = useRef<HTMLElement | null>(null);
  const aside = useRef<HTMLElement>(null);
  const focusTabOnOpen = useRef(false);

  // ✎ D-584: ONE model — the button, the tab badge and the list.
  // ✎ integ-issues-stale-header AC-0: the end of a recalculation awaited by the shown validation — silent validation once more.
  const revalidateAfterRecalc = useMemo(
    () => (onRevalidate === undefined ? null : () => void onRevalidate([]).catch(() => undefined)),
    [onRevalidate],
  );
  const periodName = usePeriodName();
  const issues = useDocumentIssues({
    documentId,
    periodKey,
    yearLayout,
    tables,
    messages,
    calc: calcIssues,
    activeCopyId,
    revalidate: revalidateAfterRecalc,
    sheetStates,
  });
  const totals = useMemo(() => issueTotals(issues, activeSheetKey), [issues, activeSheetKey]);
  // ✎ fx-issues-counters-1215: ONE summary with an explicit scope for the button, tabs, the "Validate" toast and the "!" of the header.
  const summary = useMemo(() => issueSummary(issues, activeSheetKey), [issues, activeSheetKey]);
  useSilentRevalidation(documentId, onRevalidate ?? null);
  // ✎ integ-fx-grid-freshness AC-2: the header "!" — from this same model (`issueErrorsKey`), not from the raw `errorCount` of tables.
  // No validation yet (`messages` — `null`) — the model knows nothing about validation errors: `null`, the header stays on the raw number.
  const queryClient = useQueryClient();
  const published = messages == null ? null : summary;
  useEffect(() => {
    queryClient.setQueryData(issueErrorsKey(documentId, periodKey), published);
  }, [queryClient, documentId, periodKey, published]);

  // Closed months of THIS period (they publish grids) — a note under the list, not a problem.
  const allAttention = useTableAttention();
  const locked = useMemo(
    () => attentionForPeriod(allAttention, periodKey).filter((table) => (table.lockedRows?.length ?? 0) > 0 || table.lockedMonths !== null),
    [allAttention, periodKey],
  );

  const focusSelectedTab = useCallback((): void => aside.current?.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]')?.focus(), []);

  // ⛔ N3-09: `takeFocus` - only for opening by a PERSON (button). Auto-opening after validation arrives
  // asynchronously (saving what was typed up to 3 s + a request) and must not steal focus from the cell editor.
  const open = (next: InspectorTab, takeFocus = true): void => {
    const active = document.activeElement;
    if (active instanceof HTMLElement && aside.current?.contains(active) !== true) opener.current = active;
    // The tab is open already: nothing will change, so the focus goes there now.
    focusTabOnOpen.current = takeFocus && next !== tab;
    if (takeFocus && next === tab) focusSelectedTab();
    setPanel(next);
  };

  // ✎ DOCUX L7: "Details / Review" of a message opens Messages; ✎ D-584: "Show issues" — Issues.
  const openRequestedRef = useRef((next: InspectorRequest) => open(next));
  openRequestedRef.current = (next: InspectorRequest) => open(next);
  useStatusRequests(useCallback((next: InspectorRequest) => openRequestedRef.current(next), []));

  const close = (refocus: boolean): void => {
    setPanel(null);
    if (!refocus) return;

    const target = opener.current?.isConnected === true ? opener.current : issuesButton.current;
    // ⚠ After the `<aside>` unmounts: otherwise focus would stay on the vanished node.
    window.setTimeout(() => target?.focus(), 0);
  };

  const toggle = (next: InspectorTab): void => {
    if (tab === next) close(true);
    else open(next);
  };

  // Focus on the active tab just after the inspector was opened from the button (not from the address on
  // load: then focus stays where navigation put it).
  useEffect(() => {
    if (!opened || !focusTabOnOpen.current) return;
    focusTabOnOpen.current = false;
    focusSelectedTab();
  }, [opened, tab, focusSelectedTab]);

  // Layout: the work area shrinks on a wide screen (see `inspector.css`).
  useEffect(() => {
    if (!opened) return undefined;
    document.body.setAttribute('data-inspector-open', '');

    return () => {
      document.body.removeAttribute('data-inspector-open');
    };
  }, [opened]);

  // A fresh validation (manual "Validate") with problems opens Issues (layout `runValidate`); a silent one does not.
  // ✎ fx-issues-counters-1215: the "Validate" toast — here, from the same model already with the result of this validation (the page increases
  // `validatedSeq` after the result lands in `messages`), not from a snapshot before it. Lazy chunk (route budget D-132).
  const lastSeq = useRef(validatedSeq);
  const sheetName = sheet?.name ?? '';
  useEffect(() => {
    if (validatedSeq === lastSeq.current) return;
    lastSeq.current = validatedSeq;
    if (totals.document > 0 && tab !== 'issues') open('issues', false);
    void import('../showValidationToast').then((module) => module.showValidationToast(summary, sheetName));
  }, [validatedSeq, totals.document]);

  // ✎ UAT 08.11: the "!" next to a row label opens Issues and puts focus on the item of this row.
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
    // ✎ D-584: an item holds the keys of all its rows (`data-issue-keys`), a closed-month row — its own.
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

  // ⛔ N3-02: the cell under the cursor belongs to the DOCUMENT. A document change (and closing
  // the page) resets it — otherwise the History/Info tabs would show the previous document's cell.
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

  // ⛔ C1-02: the inspector root is subscribed to the cell under the cursor (`useInspectedCell` below), so it
  // renders on EVERY cursor move in the grid. The list (`IssuesPanel`, `memo`) must not
  // repaint because of this: the callback is stable, and fresh page actions go through a ref.
  const goLatest = useRef<(target: IssueTarget) => void>(() => undefined);
  goLatest.current = (target) => {
    switch (target.type) {
      case 'finding':
        onSelectFinding(target.finding);
        break;
      case 'cell':
        onRevealCell?.(target.tableInstanceId, target.rowKey, target.columnCode, target.periodKey);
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
  // ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-2): "Go to sheet" — an item of another sheet without its own action (document list).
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

  // ✎ LAND-YEAR L7b: a "year" document — "Year 2026" instead of the anchor month ("January 2026" read as "January is shown").
  const periodLabel = yearLayout ? yearLabel(periodKey) : periodName(periodKey);
  const single = [...issues.items, ...(issues.noted ?? [])].every((item) => issueOnSheet(item, activeSheetKey));

  const cell = useInspectedCell();
  const cellTable =
    cell === null
      ? undefined
      : tables.find((table) => table.tableInstanceId === cell.tableInstanceId && periodOfTable(table, periodKey) === cell.periodKey);
  // ⛔ A cell of another document, period or a table that is not here is not this cell.
  const shownCell = cellTable === undefined ? null : cell;
  // F337: a cell of a table of source events has the history and the state of its own month.
  const cellPeriod = shownCell?.periodKey ?? periodKey;
  // ✎ UAT 08.11 (d5) / DOCUX 27.11: "<row, as in the formula bar> · Column: <name>".
  const shownAddress =
    shownCell === null
      ? ''
      : addressChip(
          shownCell.rowKey,
          `${t('inspector.info.column')}: ${shownCell.columnHeader.length > 0 ? shownCell.columnHeader : shownCell.columnCode}`,
          shownCell.rowLabel,
        );

  // No cell - the "This cell" mode is impossible: the switch returns to the sheet log and stays consistent,
  // and the next cell selection does NOT turn it on by itself (content is not swapped without a human action).
  useEffect(() => {
    if (shownCell === null && historyMode === 'cell') setHistoryMode('sheet');
  }, [shownCell, historyMode]);

  // ✎ D-584: no messages tab while there are no messages (a person does not see an empty tab).
  const showMessages = noticeCount > 0 || tab === 'status';
  const edges = useTabStrip(tabStrip, tab, `${String(opened)}:${String(totals.document)}:${String(noticeCount)}:${String(showMessages)}`);

  return (
    <>
      <InspectorTriggers
        totals={totals}
        // ✎ submitted-months AC-4: the document tables are not there yet — "0 on this sheet · 33 in document" would be untrue.
        loading={tables.length === 0}
        checked={issues.checked}
        single={single}
        noted={(issues.noted ?? []).length > 0}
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
          {/* ✎ AC-0: the inspector width is dragged by the left edge (and with arrows); it is remembered. */}
          <InspectorResizeHandle />
          <div className="ecr-insp-head">
            <h2>
              {t('inspector.title')}
              {/* ✎ UAT 08.11 (d5): the header names the period FOR WHICH everything below is shown — the same `periodKey` as the
                  grid and validation; a cell of another period is not shown here (`shownCell`). */}
              <span className="ecr-insp-chip" data-inspector-period={periodKey}>
                {periodLabel}
              </span>
              {shownCell !== null && (
                // ✎ UAT 08.11 (d5): the chip showed "rowKey · columnCode", while in monthly tables the column code is the
                // month name ("August"), and the chip next to the title read as a period. Now — "Column: <name>".
                <span
                  className="ecr-insp-chip"
                  data-inspector-address=""
                  data-inspector-column={shownCell.columnCode}
                  // ✎ DOCUX: the hint — the same human address (the chip is cut with "…"); the technical one — in Info.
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
            <Tabs.List
              ref={tabStrip}
              className="ecr-tab-strip"
              aria-label={t('inspector.tabsLabel')}
              data-edge-left={edges.left ? '' : undefined}
              data-edge-right={edges.right ? '' : undefined}
            >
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
                reopen={reopenAction}
                waiting={waitingContext}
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
                periodKey={cellPeriod}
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

/** Buttons above the grids: "3 on this sheet · 12 in document" and "History" (layout: `#doc-issues-btn`, `#doc-history-btn`). */
function InspectorTriggers({
  loading,
  totals: allTotals,
  checked: allChecked,
  single,
  noted: allNoted,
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
  /** The panel has lines that no number counts (D-616). */
  noted: boolean;
  tab: InspectorTab | null;
  issuesButton: RefObject<HTMLButtonElement | null>;
  onIssues: () => void;
  onHistory: () => void;
  extra?: ReactNode;
}): JSX.Element {
  // ✎ D-584: "0" next to a problem elsewhere in the document never happens — the button counts ALL document problems.
  // ✎ submitted-months AC-4: the document is still loading — neutral "Issues" without numbers and without "No issues".
  const totals: IssueTotals = loading ? { sheet: 0, document: 0, sheetErrors: 0, documentErrors: 0 } : allTotals;
  const checked = loading ? false : allChecked;
  const tone = totals.document === 0 ? 'gray' : totals.documentErrors > 0 ? 'statusError' : 'statusWarning';
  // D-616: with such lines only the button says so, never "No issues" over a panel that has something to read.
  const notesOnly = !loading && allNoted && totals.document === 0;
  const label = notesOnly ? t('inspector.issues.notesOnly') : triggerLabel(totals, checked, single);
  // ✎ fx-doc-discussion-history-placement: Issues — in the status row, right after the texts; "Discussion · History" — on the
  // "Document header" row, or next to Issues when the document has no such row. Never a row of their own.
  const slot = useHeadSlot('inspector');
  const headerTools = useHeadSlot('headerTools');
  const headerRow = useHeaderRow();
  const onHeaderRow = slot !== null && headerTools !== null && headerRow === 'present';
  const placeUnknown = slot !== null && headerRow === 'pending';

  const issuesButtonElement = (
    <Button
      ref={issuesButton}
      size="xs"
      variant={tab === 'issues' ? 'light' : 'subtle'}
      color={tone}
      // CL-15 (B-1): neutral state — the `dimmed` theme token (contrast ≥ 4.5:1 in both themes), not `gray.6`.
      {...(tone === 'gray' ? { c: 'dimmed' } : {})}
      aria-pressed={tab === 'issues'}
      title={
        totals.document === 0 && !checked
          ? [t('inspector.notValidatedTitle'), ...(notesOnly ? [t('inspector.issues.notesOnlyTitle')] : [])].join('. ')
          : notesOnly
            ? t('inspector.issues.notesOnlyTitle')
            : t('inspector.issues.triggerTitle', { sheet: totals.sheet, document: totals.document })
      }
      leftSection={
        <Glyph
          d={
            totals.document === 0 && checked && !notesOnly
              ? 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18zM8 12.5l3 3 5-6'
              : 'M12 4l9 16H3zM12 10v4M12 17v.5'
          }
        />
      }
      onClick={onIssues}
      data-inspector-issues={totals.document === 0 && !checked ? 'none' : String(totals.document)}
      data-inspector-issues-sheet={totals.sheet}
      data-inspector-notes={notesOnly || undefined}
    >
      {label}
    </Button>
  );

  const secondary = (
    <>
      {/* Not a part of `extra`: a person without the discussion sees it too. */}
      <span ref={headSlotRef.changes} style={{ display: 'contents' }} data-head-changes="" />
      {extra}
      <ActionIcon
        size="sm"
        variant={tab === 'history' ? 'light' : 'subtle'}
        color="gray"
        aria-pressed={tab === 'history'}
        aria-label={t('inspector.historyButton')}
        title={t('inspector.historyButton')}
        onClick={onHistory}
        data-head-history=""
      >
        <Glyph d="M3.5 12a8.5 8.5 0 1 0 2.8-6.3M3 4v5h5M12 8v4l3 2" />
      </ActionIcon>
    </>
  );

  // No header slots (separate render, the header chunk is still loading) — everything together, as it was.
  const group = (
    <Group gap="xs" wrap="nowrap" data-inspector-triggers="">
      {issuesButtonElement}
      {!onHeaderRow && !placeUnknown && secondary}
    </Group>
  );

  return (
    <>
      {slot === null ? group : createPortal(group, slot)}
      {onHeaderRow &&
        createPortal(
          <Group gap="xs" wrap="nowrap" data-inspector-triggers="" data-inspector-row="header">
            {secondary}
          </Group>,
          headerTools,
        )}
    </>
  );
}

/**
 * ✎ 12.11 (human): closed months — one per row, by row name and months; a click leads to the row; "Reopen …" — only with the right.
 * ✎ D-584: this is not a problem that can be fixed in a cell, — a note UNDER the list, not counted.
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
 * History window of one cell: the last 12 months. ⚠ For the address of one cell the server allows
 * up to 396 days (`GetCellChangesHandler.MaxCellWindow`);
 * 365 + the "before" day inclusive — with a margin.
 */
function historyWindow(): { from: string; to: string } {
  const today = new Date();
  const from = new Date(today.getFullYear() - 1, today.getMonth(), today.getDate());

  return { from: formatDateOnly(from), to: formatDateOnly(today) };
}

export type HistoryMode = 'sheet' | 'cell';

/**
 * History tab: TWO explicit modes - the sheet log ("Sheet log") and the history of the selected cell ("This cell").
 *
 * ⛔ Selecting a cell does NOT silently swap the content: the mode is changed only by a person with the switch. "This cell" is disabled while there is
 * no cell; clearing the selection in cell mode returns to the sheet log (the switch state stays consistent).
 * The title always names WHOSE history is shown (sheet and period, or cell and column).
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
        <CellHistory documentId={documentId} periodKey={cell?.periodKey ?? periodKey} cell={cell} />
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
  const periodName = usePeriodName();
  const history = useCellChanges(
    {
      ...window12,
      documentId,
      rowKey: cell?.rowKey ?? null,
      columnDefId: cell?.columnDefId ?? null,
      // AN-98: the period goes into the request — the server returns the 50 NEWEST changes of exactly this period, not the 50 oldest
      // for the year across all periods, of which the client kept a few.
      periodKey,
      limit: 50,
    },
    cell !== null,
  );

  if (cell === null) {
    return <Empty title={t('inspector.noCellTitle')} hint={t('inspector.noCellHint')} />;
  }

  const { lost, notice } = keptRead(history);
  if (lost !== null) return <Box p="sm">{lost}</Box>;

  if (history.data === undefined) {
    return (
      <Text size="sm" c="dimmed" p="sm" role="status">
        {t('inspector.loading')}
      </Text>
    );
  }

  const { items, ownerPeriod } = cellHistoryItems(history.data.items, periodKey);

  // F183L1: the project was moved between versions, and of some entries it is not certain to which column they belong.
  const mayMiss = history.data.mayMissEntries && (
    <Text size="xs" c="dimmed" px="sm" pt="xs" data-inspector-may-miss="">
      {t('inspector.history.mayMissEntries')}
    </Text>
  );

  if (items.length === 0) {
    return (
      <>
        {notice}
        {mayMiss}
        <Empty title={t('inspector.noHistoryTitle')} hint={t('inspector.noHistoryHint')} />
      </>
    );
  }

  return (
    <>
      {notice}
      {mayMiss}
      {/* Q-17: changes came from the owner period — name it, so that "changed in January" does not read as a foreign month.
          ✎ B178: only for a NON-monthly value (year anchor, L7c). A monthly column (`ownerPeriodKey` set) belongs to
          its own month — history from its period is not "common to all months of the year"; the list is the same, no note. */}
      {ownerPeriod !== null && (cell.ownerPeriodKey ?? null) === null && (
        <Text size="xs" c="dimmed" px="sm" pt="xs" data-inspector-owner-period={ownerPeriod}>
          {t('inspector.history.ownerPeriodNote', { period: periodName(ownerPeriod) })}
        </Text>
      )}
      <TruncatedListNote list={{ items, nextCursor: history.data.nextCursor }} />
      <div role="list" data-inspector-history="">
        {items.map((change) => (
          <div key={`${change.changedAt}:${String(change.changedByUserId)}:${change.newValue ?? ''}`} role="listitem" className="ecr-insp-hist">
            <Group justify="space-between" gap="xs" wrap="nowrap">
              {/* AN-115: an edit and an import — the person's name; recalculation/integration/migration — "System". */}
              {/* ✎ D-461: the same hint as in the log: for a system change — who started it. */}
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
              {/* ✎ integ-issues-source-this-sheet AC-4: a reference column — the record name (as in the cell and the sheet log), the raw
                  id — only in the hint (technical details). */}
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
                {`${t('audit.origin')}: ${originLabel(change.origin)}`}
              </Badge>
              {change.isLateEdit && (
                <Badge size="xs" variant="light" color="statusWarning" radius="sm" tt="none">
                  {t('inspector.lateEdit')}
                </Badge>
              )}
            </Group>
            {/* ✎ D-461: the reason for a manual value instead of a formula — in words under the origin. */}
            <HistoryReason reason={change.reason} />
          </div>
        ))}
      </div>
    </>
  );
}

/**
 * Cell changes shown by History, and the owner period if they came NOT from the viewed period.
 *
 * ⚠ The log addresses a DOCUMENT cell; the reporting period is a separate axis (`R-A6`). The server filters by `periodKey`, and for
 * a "months in columns" table (Q-17) reads the column's OWNER period (a non-monthly one — the year anchor): that is where PATCH writes
 * the edit. Then the whole page is from one foreign period, and it is shown with a note. A mixed page (server without
 * routing) — a safety second line, as before: only the viewed period.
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

/** ✎ D-461: "Reason: …" of a cell history row; without a reason — nothing (`cellChangeReasonText`). */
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
   * ✎ LAND-YEAR L7a (plan item 7): a "year" document — `messages` of the yearly validation result (`null` — not validated).
   * Not set — a per-month copy: the table state for the viewed period, as before.
   */
  year?: { readonly messages: readonly ValidationFindingDto[] | null };
}): JSX.Element {
  const periodName = usePeriodName();
  // ⚠ The same query key as in `SheetFillSummary`: no extra request.
  const status = useTableStatus(documentId, periodKey);
  // ✎ DOCUX: "Calculated by" / "Read by" — column origin from the slice (contract doc-ux-server, D-577).
  const provenance = provenanceFrom(cell?.provenance);

  if (cell === null || table === undefined) {
    return <Empty title={t('inspector.noCellTitle')} hint={t('inspector.noCellHint')} />;
  }

  // ✎ LAND-YEAR L7a: year — table issues for ALL months (the yearly result aggregate, the same as in Issues), not
  // only of the anchor run from `tables/status`; `null` — not validated (`—`).
  const tableStatus = year === undefined ? status.data?.find((row) => row.tableDefId === table.tableDefId) : yearTableIssues(year.messages, table.tableDefId);

  // ✎ DOCUX (live pass 27.11): the row — with the same label as in the formula bar and the address chip ("Row 18"); the technical key
  // ("p1-T3_00-0018 · Land_TypeFuel") — only as the last line "Technical address", monospaced, for support.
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
    // ✎ DOCUX: a reference cell — the record name, as in the cell itself; the record id — next to it, for support ("Diesel (id 37)").
    cell.valueLabel == null
      ? { label: t('inspector.info.value'), value: cell.value.length === 0 ? null : cell.value, mono: true }
      : { label: t('inspector.info.value'), value: t('inspector.info.valueWithId', { label: cell.valueLabel, id: cell.value }) },
    // ✎ LAND-YEAR L7a: year — WHOSE cell: a monthly column belongs to its own month, the rest — to the year (anchor, yearly aggregate).
    ...(year === undefined
      ? []
      : [
          {
            label: t('inspector.info.period'),
            value: cell.ownerPeriodKey == null ? yearLabel(periodKey) : periodName(cell.ownerPeriodKey),
          },
        ]),
    { label: t('inspector.info.table'), value: tableTitleOf(table) },
    {
      label: t('inspector.info.tableIssues'),
      // ⛔ `null` — "not validated"/"hidden", and it is "—", not 0.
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

/** ✎ LAND-YEAR L7a: table errors and warnings in the yearly validation result; `null` — not validated. */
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

/** Linear icon of the layout (`kit.js` `E.icon`); decorative — the label is given by the button. */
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
