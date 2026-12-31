import { Suspense, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type JSX, type ReactNode } from 'react';
import { useMediaQuery } from '@mantine/hooks';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { tableStatus, useTableStatus } from '@/features/documents/api';
import { tableStatusKey } from '@/features/documents/tableStatusKey';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { headSlotRef } from '@/features/documents/header/headSlots';
import { countByTable, issuesOfSheet } from '@/features/calculationIssues/calculationIssuesModel';
import { useLockedMonths } from '@/features/calculationIssues/useLockedMonths';
import { useCalculationIssues } from '@/features/calculationIssues/useCalculationIssues';
import { calculationIssuesYearKey, getCalculationIssues } from '@/features/calculationIssues/api';
import { focusSoon } from '@/shared/a11y/focus';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { useUrlState } from '@/shared/ui/useUrlState';
import { GridHScroll } from './GridHScrollSlot';
import { GridKeyHint } from './GridKeyHint';
import { useAnyMonthSubmitted } from './monthColumnStatus';
import { useSheetLiveRefresh } from './liveRefresh/SheetLiveRefresh';
import { SheetTables, type SheetTablesProps } from './SheetTables';
import { Icon, tableName } from './tableNavigatorParts';
import { TableNavigator } from './TableNavigatorSlot';
import { buildTableTree, findByKey, lastTableStorageKey, resolveTable, tableUrlKey, withIssueCounts } from './tableTreeModel';
import { issueErrorsKey, type PublishedIssues } from '@/features/documents/issues/issueErrorsKey';
import type { DocumentTableDto } from '@/api/types';
import { isByMonth, periodOfTable } from '@/features/documents/tablesByMonth';
import { publishShownTable } from './shownTable';
import { PanelNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// Only a sheet with something submitted needs it.
const SinceSubmission = lazyPart(() => import('./SinceSubmission'), PanelNotLoaded);

/** Width from which the tree is a layer over the table (mockup: `@media (max-width:900px)`). */
export const NarrowNavigatorQuery = '(max-width: 900px)';

/** Memory of "tree hidden" between document openings (wide screen only): `1` hidden, `0` shown, absent — default. */
const NavigatorHiddenKey = 'ecr.tableNavigator.hidden';

const NavigatorId = 'ecr-table-navigator';

/** URL parameter of the "full screen" mode (`&full=1`): survives reloads and links. */
export const FullParam = 'full';

const ExpandIcon = 'M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5';
const CollapseIcon = 'M9 4v5H4M15 4v5h5M9 20v-5H4M15 20v-5h5';

type SheetWorkspaceProps = Pick<
  SheetTablesProps,
  'documentId' | 'periodKey' | 'periodEnd' | 'readOnly' | 'sheetState' | 'tables'
> &
  BottomBarProps;

/** Data for the bottom row (✎ ui-sheet-bottom): the sheet strip + the table's horizontal scroll in one row. */
export type BottomBarRenderer = (scroll: ReactNode) => ReactNode;

interface BottomBarProps {
  /** Renders the bottom row under the table; scroll — the table's horizontal scroll for its right part. */
  readonly bottomBar?: BottomBarRenderer | undefined;
  /** Extra actions on the right of the table strip (CALC-RESULTS: "All months"). */
  readonly tableBarEnd?: ReactNode | undefined;
}

/**
 * Esc exits full screen ONLY when nothing else is waiting for it: the cell editor (Esc cancels
 * the edit), an open layer (dialog, menu, list) and input fields have their own Esc.
 */
export function shouldExitOnEscape(event: KeyboardEvent): boolean {
  if (event.key !== 'Escape' || event.defaultPrevented) return false;

  const target = event.target instanceof Element ? event.target : null;
  const own = 'input, textarea, select, [contenteditable="true"], [contenteditable=""], [data-mantine-stop-propagation]';
  if (target?.closest(own) != null) return false;

  const layers = 'revogr-edit, .edit-input-wrapper, [role="dialog"], [role="menu"], [role="listbox"]';
  return document.querySelector(layers) === null;
}

/** Ctrl+Shift+Enter (Cmd on macOS) — used neither by the grid nor by the browser. */
export function isFullToggleKey(event: KeyboardEvent): boolean {
  return event.key === 'Enter' && event.shiftKey && (event.ctrlKey || event.metaKey) && !event.altKey;
}

/**
 * Sheet workspace (`UI-22`): on the left the tree of tables with states, on the right ONE table.
 *
 * Mockup — `docs/design/hybrid/screen-document.js` (`.split > .side.doc-nav` + `.doc-work`,
 * `.tablebar` with the `panelL` toggle), screenshot `ui-adoption/mockup/02-doc-light.png`.
 *
 * ⚠ The selected table is in the URL (`?table=<code>`, like `?sheet=`): a link restores the selection.
 * `?view=all` — the former stack of all tables with lazy mounting (`SheetTables`, `stack`):
 * it is not in the mockup, kept as a fallback mode and for `e2e/lazyTables.spec.ts`.
 *
 * ✎ ui-sheet-focus (A): the panel has "‹ Hide" in the header and collapses to a narrow strip with a badge; on a
 * sheet with ONE table it is collapsed by default. (B): `&full=1` — the table at full screen (in-app:
 * `position: fixed`, the rest of the page `inert`; the grid is NOT remounted, so edits, Undo, selection and
 * scroll are preserved).
 *
 * ⚠ Lives in the grid chunk (`DocumentPage` takes it via `import()`), so it adds nothing to the route
 * budget (`D-132`).
 */
export function SheetWorkspace({
  documentId,
  periodKey,
  periodEnd = null,
  readOnly,
  sheetState,
  tables,
  bottomBar,
  tableBarEnd,
}: SheetWorkspaceProps): JSX.Element {
  const [view] = useUrlState('view');
  const [tableKey, setTableKey] = useUrlState('table');
  const [fullParam, setFullParam] = useUrlState(FullParam);
  const status = useTableStatus(documentId, periodKey);
  // F337: what is filled in and wrong in a table of source events is counted for the month it shows.
  const eventMonth = tables.map((table) => periodOfTable(table, periodKey)).find((own) => own !== periodKey) ?? null;
  const monthStatus = useQuery({
    queryKey: tableStatusKey(documentId, eventMonth ?? periodKey),
    queryFn: () => tableStatus(documentId, eventMonth ?? periodKey),
    enabled: eventMonth !== null,
  });
  const periodName = usePeriodName();
  // LIVE-REFRESH B2/B3: "Refresh" (Shift+F5) and the polite banner about other users' changes on this sheet.
  const live = useSheetLiveRefresh({ documentId, periodKey, tables });

  // The key: another copy or month starts anew, without the frames of the previous one.
  const anyMonthSubmitted = useAnyMonthSubmitted(documentId, tables[0]?.sheetDefId ?? 0, periodKey, tables[0]?.sheetCopyId ?? null);
  const sinceSubmission =
    tables.length > 0 && (sheetState === 'Submitted' || anyMonthSubmitted) ? (
      <Suspense fallback={null}>
        <SinceSubmission
          key={`${String(tables[0]?.sheetDefId)}:${String(tables[0]?.sheetCopyId ?? '')}:${String(periodKey)}`}
          documentId={documentId}
          periodKey={periodKey}
          tables={tables}
        />
      </Suspense>
    ) : null;

  const narrow = useMediaQuery(NarrowNavigatorQuery, false, { getInitialValueInEffect: false }) === true;
  // `null` — the person did not choose a state: a sheet with one table is collapsed, the rest are expanded.
  const [choice, setChoice] = useState<boolean | null>(readHidden);
  const hiddenWide = choice ?? tables.length <= 1;
  const [openNarrow, setOpenNarrow] = useState(false);
  const navigatorOpen = narrow ? openNarrow : !hiddenWide;
  const full = fullParam === '1' && view !== 'all';

  // F361: one count with Issues (published by the inspector). The month of source events is counted by its own status below.
  const tableIssues = useQuery<PublishedIssues | null>({ queryKey: issueErrorsKey(documentId, periodKey), enabled: false }).data?.tables;
  const statuses = useMemo(() => {
    const counted = withIssueCounts(status.data, tables, tableIssues);
    if (eventMonth === null || counted === undefined) return counted;
    const events = new Set(tables.filter(isByMonth).map((table) => table.tableDefId));

    return [...counted.filter((row) => !events.has(row.tableDefId)), ...(monthStatus.data ?? []).filter((row) => events.has(row.tableDefId))];
  }, [eventMonth, status.data, monthStatus.data, tables, tableIssues]);
  const items = useMemo(() => buildTableTree(tables, statuses), [tables, statuses]);

  // AN-69: "rows without a rule" marks in the tree. A sheet is the original or one copy, so the copy is taken from the tables;
  // the request is the same as in the page panel (one key - one request), a read error here silently means no marks.
  const sheetCopyId = tables[0]?.sheetCopyId ?? null;
  const monthIssues = useCalculationIssues(documentId, periodKey, sheetCopyId);
  // ✎ ux-b48-commit-requests: a "year" document — when Issues reads the yearly list (the query is active), the tree badges are counted from IT: the same
  // list as in the panel, and the same moment (settle puts it in the cache at once), not a second list that lags behind. Without the query — as before.
  const yearIssues = useQuery({
    queryKey: calculationIssuesYearKey(documentId, periodKey, sheetCopyId),
    queryFn: () => getCalculationIssues(documentId, periodKey, sheetCopyId, true),
    enabled: false,
  });
  const yearListRead = useQueryClient().getQueryCache().find({ queryKey: calculationIssuesYearKey(documentId, periodKey, sheetCopyId), exact: true })?.isActive() === true;
  const issuesQuery = yearListRead && yearIssues.data !== undefined ? { ...monthIssues, data: yearIssues.data } : monthIssues;
  // ✎ integ-required-inputs-submit-gap AC-3: the table badge does not count "Missing input" of a submitted/approved month (the "year" row carries
  // `monthNumber`; month states are read only when such rows exist — a monthly document does not make a new request).
  const yearRows = Array.isArray(issuesQuery.data?.items) && issuesQuery.data.items.some((issue) => issue.monthNumber != null);
  const lockedMonths = useLockedMonths(documentId, periodKey, yearRows, tables);
  const issueCounts = useMemo(
    () => countByTable(issuesOfSheet(issuesQuery.data, tables, sheetCopyId, lockedMonths)),
    [issuesQuery.data, tables, sheetCopyId, lockedMonths],
  );

  /*
   * ✎ integ-sheet-open-table AC-2: without an address — the sheet's last viewed table > the first with problems > the first with data >
   * the first. Once statuses and problems are known, the choice is pinned (`pinned`) — afterwards it does not "jump" because of new counters
   * after saving; the address does not change (links and `focusMonth` of other parts of the page stay as they are). The shown
   * table is seen by both the chat (`shownTable`) and the sheet memory.
   */
  const sheetIdentity = `${String(documentId)}|${tables[0]?.sheetCode ?? ''}|${String(tables[0]?.sheetCopyId ?? '')}`;
  const [pinned, setPinned] = useState<{ readonly sheet: string; readonly key: string } | null>(null);
  const remembered = useMemo(() => (tables[0] === undefined ? null : readLastTable(documentId, tables[0])), [documentId, tables]);
  const selected = resolveTable(tableKey, tables, {
    remembered: pinned?.sheet === sheetIdentity ? pinned.key : remembered,
    issueCounts,
    statuses,
  });
  const selectedId = selected?.tableInstanceId;
  const hintsReady = !status.isPending && !issuesQuery.isPending;
  const selectedKey = selected === undefined ? null : tableUrlKey(selected, tables);
  useEffect(() => {
    if (selected === undefined || selectedKey === null || view === 'all') return;
    if (hintsReady && pinned?.sheet !== sheetIdentity && findByKey(tableKey, tables) === undefined) {
      setPinned({ sheet: sheetIdentity, key: selectedKey });
    }
    writeLastTable(documentId, selected, selectedKey);
    publishShownTable(selectedKey);
  }, [selected, selectedKey, tableKey, tables, hintsReady, view, documentId, pinned, sheetIdentity]);
  useEffect(() => () => publishShownTable(null), []);

  const work = useRef<HTMLDivElement>(null);
  // Frame of the table panel (grids + bottom row) and the slot that was last focused (the "all tables" mode).
  const panel = useRef<HTMLDivElement>(null);
  const [focusedSlot, setFocusedSlot] = useState<string | null>(null);
  const split = useRef<HTMLDivElement>(null);
  const fullBtn = useRef<HTMLButtonElement>(null);
  // The table whose header should receive focus after a selection in the tree (click, Enter).
  const [focusFor, setFocusFor] = useState<number | null>(null);
  // Where to move focus after collapsing/expanding the panel (the pressed button disappears).
  const focusAfterToggle = useRef<'rail' | 'hide' | null>(null);

  const select = useCallback(
    (tableInstanceId: number) => {
      const table = tables.find((candidate) => candidate.tableInstanceId === tableInstanceId);
      if (table === undefined) return;
      setTableKey(tableUrlKey(table, tables));
    },
    [tables, setTableKey],
  );

  useEffect(() => {
    if (focusFor === null || focusFor !== selectedId) return;
    setFocusFor(null);
    focusSoon(
      work.current?.querySelector<HTMLElement>(`[data-table-slot="${String(focusFor)}"] [data-table-title]`),
    );
  }, [focusFor, selectedId]);

  useEffect(() => {
    const where = focusAfterToggle.current;
    if (where === null) return;
    focusAfterToggle.current = null;
    const selector = where === 'rail' ? '[data-testid="table-navigator-rail-btn"]' : '[data-testid="table-navigator-hide"]';
    focusSoon(split.current?.querySelector<HTMLElement>(selector));
  }, [navigatorOpen]);

  // The last KNOWN state of the mode: what is already committed, or what has just been requested (`setFull`).
  //
  // ⛔ e2e flake `sheetFocus.spec.ts:121` (run 41186933182, attempt 1): react-router updates the URL
  // immediately, but the render happens in `startTransition`; on a slow CI after exit (Ctrl+Shift+Enter) the tree still
  // showed "Exit full screen" for ~200 ms, and a click on the button, which took its decision from the rendered `full`,
  // turned the already-off mode OFF a second time (the URL did not change). Now both entry points (button and keys)
  // toggle from this ref: `setFull` writes to it at once, and the render syncs it only when `full` changes
  // (layout effect — after commit), so a stale re-render of the old tree does not overwrite the request.
  const fullRef = useRef(full);
  useLayoutEffect(() => {
    fullRef.current = full;
  }, [full]);

  const setFull = useCallback(
    (next: boolean, refocus: boolean) => {
      fullRef.current = next;
      setFullParam(next ? '1' : null);
      if (refocus) focusSoon(fullBtn.current);
    },
    [setFullParam],
  );

  // Keys: enter/exit Ctrl+Shift+Enter (capture — before the grid), Esc — only per `shouldExitOnEscape`.
  //
  // ⛔ e2e flake (Ctrl+Shift+Enter sometimes "did not turn on" the mode): the handler lived in an effect depending on
  // `full` and `setFull`, so between the URL change and listener re-registration there was a window with a STALE `full`,
  // and remounting the page after autosave gave two listeners at once — the second (with the opposite
  // `full`) cancelled the first's decision in the same event. Now there is ONE listener per `view`, the state is taken from
  // the current URL (not from the closure), `setFull` goes through a ref, and an event that has already been handled
  // (`defaultPrevented`) is skipped by the second listener.
  const setFullRef = useRef(setFull);
  setFullRef.current = setFull;

  useEffect(() => {
    if (view === 'all') return;

    const fullNow = (): boolean => fullRef.current;

    const onKey = (event: KeyboardEvent): void => {
      if (event.defaultPrevented) return;

      if (isFullToggleKey(event)) {
        const target = event.target instanceof Element ? event.target : null;
        const inEditor = target?.closest('input, textarea, select, [contenteditable="true"]') != null;
        const inside = target === null || target === document.body || work.current?.contains(target) === true;
        if (inEditor || !inside) return;
        event.preventDefault();
        event.stopPropagation();
        const wasFull = fullNow();
        setFullRef.current(!wasFull, wasFull);
        return;
      }

      if (fullNow() && shouldExitOnEscape(event)) {
        event.preventDefault();
        setFullRef.current(false, true);
      }
    };

    document.addEventListener('keydown', onKey, true);
    return () => document.removeEventListener('keydown', onKey, true);
  }, [view]);

  // Full screen: everything that does not lead to the table is `inert` (keyboard and screen reader do not reach hidden content).
  useEffect(() => {
    if (!full) return;
    const touched: Element[] = [];
    let node: Element | null = work.current;
    while (node?.parentElement != null && node.parentElement !== document.body) {
      const parent: Element = node.parentElement;
      for (const sibling of Array.from(parent.children)) {
        if (sibling !== node && !sibling.hasAttribute('inert')) {
          sibling.setAttribute('inert', '');
          touched.push(sibling);
        }
      }
      node = parent;
    }
    document.body.setAttribute('data-sheet-full', '');

    return () => {
      for (const element of touched) element.removeAttribute('inert');
      document.body.removeAttribute('data-sheet-full');
    };
  }, [full]);

  const panelClass = bottomBar === undefined ? 'ecr-sheet-panel' : 'ecr-sheet-panel ecr-sheet-panel--bar';

  if (view === 'all') {
    // Several tables: one bottom row, under the last one; scrolling belongs to the table that was last focused.
    const hostOf = (): HTMLElement | null =>
      panel.current?.querySelector<HTMLElement>(focusedSlot === null ? '[data-table-mounted="true"]' : `[data-table-slot="${focusedSlot}"]`) ?? null;
    return (
      <>
        {live.part}
        {live.banner}
        {sinceSubmission}
        <div className="ecr-live-row">
          <GridKeyHint readOnly={readOnly} />
          {live.button}
        </div>
        <div
          ref={panel}
          className={panelClass}
          onFocusCapture={(event) => {
            const slot = (event.target as HTMLElement).closest('[data-table-slot]')?.getAttribute('data-table-slot');
            if (slot !== null && slot !== undefined) setFocusedSlot(slot);
          }}
        >
          <SheetTables
            documentId={documentId}
            periodKey={periodKey}
            periodEnd={periodEnd}
            readOnly={readOnly}
            sheetState={sheetState}
            tables={tables}
          />
          {bottomBar?.(<GridHScroll resolveHost={hostOf} container={() => panel.current} watch={focusedSlot} />)}
        </div>
      </>
    );
  }

  const toggleNavigator = (): void => {
    if (narrow) {
      setOpenNarrow((value) => !value);
      return;
    }

    focusAfterToggle.current = hiddenWide ? 'hide' : 'rail';
    const nextHidden = !hiddenWide;
    writeHidden(nextHidden);
    setChoice(nextHidden);
  };

  const toggle = (
    <button
      type="button"
      className="ecr-icon-btn"
      aria-expanded={navigatorOpen}
      aria-controls={NavigatorId}
      aria-label={t('grid.tree.toggle')}
      title={t('grid.tree.toggle')}
      data-testid="table-navigator-toggle"
      onClick={toggleNavigator}
    >
      <Icon path="M4 5h16v14H4zM9 5v14" />
    </button>
  );

  const fullLabel = t(full ? 'grid.full.exit' : 'grid.full.enter');
  const fullButton = (
    <button
      ref={fullBtn}
      type="button"
      className="ecr-full-btn"
      aria-label={fullLabel}
      title={`${fullLabel} (Ctrl+Shift+Enter)`}
      data-testid="sheet-full-toggle"
      data-full={full ? 'true' : 'false'}
      onClick={() => {
        setFull(!fullRef.current, false);
      }}
    >
      <Icon path={full ? CollapseIcon : ExpandIcon} size={16} />
      {full && <span>{fullLabel}</span>}
    </button>
  );

  const sheetName = localized(selected?.sheetNameL10n ?? tables[0]?.sheetNameL10n ?? { values: {} });

  const page = (
    <div ref={split} className="ecr-doc-split">
      <TableNavigator
        id={NavigatorId}
        items={items}
        issueCounts={issueCounts}
        selectedTableInstanceId={selectedId}
        hidden={!navigatorOpen || full}
        onCollapse={toggleNavigator}
        onSelect={(tableInstanceId) => {
          select(tableInstanceId);
          setFocusFor(tableInstanceId);
          // ⚠ Narrow screen: the tree is a layer over the table, and after a selection it gets in the way.
          if (narrow) setOpenNarrow(false);
        }}
      />
      {!navigatorOpen && !narrow && !full && (
        <div className="ecr-tnav-rail" data-testid="table-navigator-rail">
          <button
            type="button"
            className="ecr-tnav-rail-btn"
            aria-expanded={false}
            aria-controls={NavigatorId}
            aria-label={`${t('grid.tree.show')} (${String(tables.length)})`}
            title={t('grid.tree.show')}
            data-testid="table-navigator-rail-btn"
            onClick={toggleNavigator}
          >
            <Icon path="M9 6l6 6-6 6" size={16} />
          </button>
          <span className="ecr-tnav-rail-count" aria-hidden="true" data-testid="table-navigator-rail-count">
            {tables.length}
          </span>
        </div>
      )}
      <div
        ref={work}
        className={full ? 'ecr-doc-work ecr-doc-work--full' : 'ecr-doc-work'}
        role={full ? 'region' : undefined}
        aria-label={full && selected !== undefined ? tableName(selected) : undefined}
        data-sheet-full={full ? '' : undefined}
      >
        {live.banner}
        {sinceSubmission}
        <div ref={panel} className={panelClass}>
          <SheetTables
            documentId={documentId}
            periodKey={periodKey}
            periodEnd={periodEnd}
            readOnly={readOnly}
            sheetState={sheetState}
            tables={tables}
            layout="single"
            fullScreen={full}
            fitHost={split}
            selectedTableInstanceId={selectedId}
            onSelectTable={select}
            titleStart={full ? undefined : toggle}
            // `UI-41`: a visible key hint on the right of the table row (in the mockup — the grid’s `aria-label`
            // and the status bar at the bottom; under a 70vh-high grid it would not be visible without scrolling).
            titleEnd={
              <>
                {full && <span ref={headSlotRef.changesFull} style={{ display: 'contents' }} />}
                {full && (
                  <span className="ecr-full-context" data-testid="sheet-full-context">
                    {sheetName} · {periodName(selected === undefined ? periodKey : periodOfTable(selected, periodKey))}
                  </span>
                )}
                <GridKeyHint readOnly={readOnly} />
                {full ? null : tableBarEnd}
                {live.button}
                {fullButton}
              </>
            }
          />
          {bottomBar?.(
            <GridHScroll
              resolveHost={() => panel.current?.querySelector<HTMLElement>('[data-table-slot][data-table-selected="true"]') ?? null}
              container={() => panel.current}
              watch={selectedId}
            />,
          )}
        </div>
      </div>
    </div>
  );

  // ⛔ First in both layouts: at another place the poll would begin anew, and a change just made would not be announced.
  return (
    <>
      {live.part}
      {page}
    </>
  );
}

/** ✎ integ-sheet-open-table: the sheet's last viewed table (URL key); storage unavailable — `null`. */
function readLastTable(documentId: number, table: DocumentTableDto): string | null {
  try {
    return window.localStorage.getItem(lastTableStorageKey(documentId, table));
  } catch {
    return null;
  }
}

function writeLastTable(documentId: number, table: DocumentTableDto, key: string): void {
  try {
    window.localStorage.setItem(lastTableStorageKey(documentId, table), key);
  } catch {
    // Storage unavailable (private mode) — the sheet simply opens by the remaining rules.
  }
}

function readHidden(): boolean | null {
  try {
    const value = window.localStorage.getItem(NavigatorHiddenKey);
    if (value === '1') return true;
    if (value === '0') return false;
    return null;
  } catch {
    return null;
  }
}

function writeHidden(hidden: boolean): void {
  try {
    window.localStorage.setItem(NavigatorHiddenKey, hidden ? '1' : '0');
  } catch {
    // Storage unavailable (private mode) — the tree simply will not remember the state.
  }
}
