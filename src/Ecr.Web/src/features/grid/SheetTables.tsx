import { QueryClientContext } from '@tanstack/react-query';
import { Suspense, useCallback, useContext, useEffect, useRef, useState, type ComponentProps, type JSX, type ReactNode, type RefObject } from 'react';
import { GridHeight, useGridFitHeight } from './gridFitHeight';
import { Box, Button, Group, Skeleton, Stack, Text } from '@mantine/core';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { isByMonth, periodOfTable, type PageTable } from '@/features/documents/tablesByMonth';
import { focusSoon } from '@/shared/a11y/focus';
import { localized } from '@/shared/i18n/localized';
import { TableChatBadge } from '@/features/tableChat/TableChatBadgeSlot';
import { t } from '@/shared/i18n';
import { DocumentGrid } from './DocumentGrid';
import { tableNumber } from './tableTreeModel';
import { completeCellNavigation, useCellNavigation } from './cellNavigation';
import { useSheetStateOfMonth } from './monthColumnStatus';
import { PanelNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/**
 * All tables of the active sheet — as ONE lazy element, grids are mounted
 * on scroll.
 *
 * ⛔ This module exists for a single boundary: everything that pulls in the `RevoGrid` core
 * lies BEHIND an `import()` expression in `DocumentPage.tsx` — hence in a separate chunk
 * — but gets into the React tree by a REGULAR render, without `React.lazy` and without
 * `<Suspense>`. Both halves of this sentence were bought by measurement, not by
 * taste.
 *
 * ⛔ WHAT WAS BREAKING (#295). `DocumentPage` drew a `<Suspense>`, and inside it
 * `active.tables.map(...)` with a LAZY `DocumentGrid`. On a document of the current
 * size (91 tables on a sheet — `Ecr.DataGen/DistributionProfile.cs`:
 * `TablesPerDocument = 90` plus the gate's control table; the numbers were taken from the
 * current `.xlsm`, `docs/01-as-is-overview.md`) the grid NEVER appeared.
 * Measurement on the stand (`tools/e2e-stand.ps1`, the same document, with the
 * number of tables cut):
 *
 *   1 table  → grid in 3 s     6 tables  → did not appear (60 s wait)
 *   4 tables → grid in 3 s     7, 8, 10  → did not appear
 *   5 tables → grid in 6–13 s  30, 91    → did not appear
 *
 * ⛔ WHAT IS TO BLAME — and what is NOT. Checked one by one, each in a separate run:
 *   — not a "heavy" table: the sixth one ALONE draws in 3 s, but any six
 *     in a row (`tables[6,12)`, `tables[10,16)`) do not;
 *   — not the number of BOUNDARIES: a `<Suspense>` per table (91 boundaries) behaves
 *     the same way;
 *   — not the `useQueries` of reference data: removed entirely — the loop remained;
 *   — not `StrictMode` (`main.tsx`): turned off — the loop remained;
 *   — not the row-label column (`__rowLabel`, #280): grids with it draw
 *     in 3 s as soon as the number of tables is below the threshold.
 * What is to blame is the combination of `lazy`/`<Suspense>` with a large number of components under
 * the boundary. A static import of the same 91 grids — 4 s; `import()` into state through an
 * effect — 5 s; `lazy` with ONE `SheetTables` element, inside which the same
 * 91 grids — never again.
 *
 * ⛔ WHAT THIS VERSION ADDS and why it was not enough to do this in #295. That
 * package removed the wait boundary — grids appeared, all 91 in 4–5 s. But
 * drawing 91 grids and making 91 slice requests for a screen where one or two tables are visible
 * is wasted work, and not only the browser pays for it:
 * `GET /documents/{id}/tables/{id}` is the system's heaviest regular request
 * (p95 budget 1.5 s on 500×60, `GetTableSliceHandler`). So `DocumentGrid`
 * is mounted only for a table that has entered the visible area (or is near
 * it) — and stays mounted forever.
 *
 * ⛔ UNMOUNTING ON SCROLL-AWAY IS NOT ALLOWED, and this is not a matter of speed.
 * `DocumentGrid` holds state that exists nowhere else: unsaved edits
 * (`pending`), confirmed values (`overrides`), Undo/Redo history
 * (`UndoStack`, ≥50 steps — requirement `B21` §12), selection, column widths.
 * Unmounting would throw all of this away silently, and scrolling back
 * would cost one more slice request.
 *
 * ⛔ THE PLACEHOLDER HEIGHT is not cosmetic but a condition without which the whole mechanism
 * is meaningless. A placeholder of zero (or arbitrarily small) height means all
 * 91 slots collapse into one screen, `IntersectionObserver` sees them all
 * at once — and everything is mounted again. So each table's slot — both empty and
 * occupied — holds `minHeight` (`TableSlotMinHeight`), matched to
 * the height of the grid itself (`DocumentGrid`: `style={{ height: '70vh' }}`).
 *
 * ⚠ `minHeight` is on the slot ALWAYS, not only on the placeholder, and this too
 * was bought by reasoning about the cascade: a freshly mounted grid has no slice yet and
 * draws its own skeleton (`AsyncBoundary`, `skeleton="table"`, ~250 px). If
 * the slot shrank from 70vh to 250 px at that moment, the layout would pull the following
 * tables into the visible area — and mounting would go in a chain, which is exactly
 * what this card avoids.
 *
 * ⚠ The table heading is visible IMMEDIATELY for ALL tables, mounted or not:
 * otherwise scrolling through a page of placeholders makes no sense — the person does not know what
 * they are passing. The same heading is also drawn by `DocumentPage` in the "grid chunk
 * is still loading" state, so the layout does not jump between these two states.
 *
 * ⚠ The budget is preserved, and that is why this is a new module, not a static import in
 * `DocumentPage`: `RevoGrid` is 79.1% of the page chunk's sources, because of it
 * the route weighed 259.2 KB against a limit of 250 (`D-132`). Vite splits the chunk by the
 * `import()` expression, not by whether `lazy` wraps it or `then` — so the split
 * stays the same.
 */
export interface SheetTablesProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** The last day of the period (`PeriodDto.periodEnd`) — `asOf` of the grid's Lookup pickers (D1-02); `null` — not yet known. */
  readonly periodEnd?: string | null;
  readonly readOnly: boolean;
  /**
   * ✎ D-442: the sheet state (`Draft`/`Submitted`/`Approved`/…) — the grid takes from it only the LOOK (approved —
   * without hatching) and the row composition (submitted/approved — no adding or deleting rows).
   */
  readonly sheetState?: string | undefined;
  readonly tables: readonly PageTable[];
  /**
   * `stack` — all tables of the sheet in a stack with lazy mounting (as before `UI-22`);
   * `single` — only the selected table is on screen (mockup `docs/design/hybrid`, document screen).
   *
   * ⛔ In `single`, grids that are already mounted are NOT unmounted when switching tables, but
   * only hidden: unsaved edits and Undo live in them (component comment above).
   */
  readonly layout?: 'stack' | 'single';
  /** The selected table for `single`. */
  readonly selectedTableInstanceId?: number | undefined;
  /** A jump from a remark requires another table (`single`, `FR-5.6`). */
  readonly onSelectTable?: (tableInstanceId: number) => void;
  /** What goes before the selected table's heading (`single`): the table tree toggle. */
  readonly titleStart?: ReactNode;
  /** What goes to the right in the heading row (`single`): the key hint (`UI-41`). */
  readonly titleEnd?: ReactNode;
  /** ✎ ui-sheet-focus: the table "full screen" — a slot without the reserved height `TableSlotMinHeight`. */
  readonly fullScreen?: boolean;
  /** ✎ fx-b82-ui-meds: the ancestor of both the slots and the table tree — it carries `--ecr-grid-h`, so that the tree (a sticky column) also does not stretch the page. */
  readonly fitHost?: RefObject<HTMLElement | null>;
}

/**
 * Table slot attribute: carries `tableInstanceId`.
 *
 * ⚠ The identifier is read FROM the DOM, not from a closure, because the observer
 * reports an ELEMENT. Keeping a separate "node → id" map would mean introducing a
 * second source of the same correspondence and monitoring its consistency on
 * every change of the table list.
 */
export const TableSlotAttribute = 'data-table-slot';

/**
 * Reserved height of a table slot.
 *
 * ⛔ `70vh` — the same height as the grid itself (`DocumentGrid`:
 * `style={{ height: '70vh' }}`). If it diverges from it, the value breaks exactly
 * what it exists for: smaller — and more slots fit on the screen than tables
 * really fit; larger — and a gap appears between tables.
 *
 * ⛔ And `+ 160px` (✎ doc-header-1366-2: +32 px - the second reserved strip of the table panel at 1181-1500 px, `gridToolbar.css`; was 128) is exactly what a mounted grid has BEYOND the grid itself:
 * the table heading, the Undo/Redo/Save panel, the status line under the panel
 * (`.ecr-grid-statusline`, AC-5: +32 px vs 96) and the `gap="xs"` gaps.
 * Without this addend the slot GROWS the moment a slice arrives — and the page
 * moves under the user's hands.
 *
 * ⛔ The price of this detail has already been paid once: `e2e/keyboardPath.spec.ts`
 * ("from login to logout using only the keyboard") went red precisely because of it.
 * The pass measures the focus ring in PIXELS: it reads the rectangle of the "Check" button,
 * captures the area around it without focus, focuses and captures
 * again (`e2e/focus.ts`). While the slots grew, the page managed to shift
 * BETWEEN these two captures — the crop stopped covering the button and
 * covered the fixed header, both captures came out identical, and the measurement gave
 * "focus ring invisible — difference 0.00%". So the broken check
 * pointed the wrong way: the ring was in place, the page was moving.
 *
 * ⚠ The constant slot height is not cosmetic and not "to please the run": a page
 * that jumps during loading misses the button in a person's hands too. This number is held
 * by `e2e/lazyTables.spec.ts` — it compares the height of an empty slot with the height of a
 * mounted one and fails as soon as they diverge.
 */
export const TableSlotMinHeight = `calc(${GridHeight} + 160px)`;

/**
 * How much earlier than appearing on screen to mount the grid.
 *
 * ⚠ Not zero: the table slice does not arrive instantly (p95 budget 1.5 s), and
 * mounting exactly at the moment of appearing would mean the person always sees the skeleton
 * first. A margin of 200 px — roughly a third of the screen — lets the grid start its
 * request while the slot is still below the fold.
 */
export const MountAheadMargin = '200px 0px';

export function SheetTables({
  documentId,
  periodKey,
  periodEnd = null,
  readOnly,
  sheetState,
  tables,
  layout = 'stack',
  selectedTableInstanceId,
  onSelectTable,
  titleStart,
  titleEnd,
  fullScreen = false,
  fitHost,
}: SheetTablesProps): JSX.Element {
  const single = layout === 'single';

  /**
   * Table instances whose grids are already mounted.
   *
   * ⚠ Within a sheet the set only GROWS — see the ban on unmounting in
   * the component comment.
   *
   * ⛔ C1-01: but ids that are NO LONGER on the sheet/period are removed from it
   * (effect below). Their grids have already been unmounted by the sheet switch (edits
   * live in `pendingStore`, Undo vanished with the grid), and ids left in the set
   * would, on returning to the sheet, mount ALL previously visited grids in one
   * commit — and each would go for its own slice.
   */
  const [mounted, setMounted] = useState<ReadonlySet<number>>(() => new Set<number>());
  // ✎ DOCUX L6-client: the server's required-input lists — as a separate node (without a request client — a test, another screen — none).
  const hasQueryClient = useContext(QueryClientContext) !== undefined;

  useEffect(() => {
    const present = new Set(tables.map((table) => table.tableInstanceId));

    setMounted((previous) => {
      let gone = false;
      for (const id of previous) {
        if (!present.has(id)) {
          gone = true;
          break;
        }
      }

      return gone ? new Set([...previous].filter((id) => present.has(id))) : previous;
    });
  }, [tables]);

  /** Slot nodes; filled by React during commit, BEFORE the effect below. */
  const slots = useRef(new Map<number, HTMLDivElement>());
  // ✎ doc-head-a2: the grid fits into the window under the header (`gridFitHeight.ts`) — "Go to" does not move the page, and the target is visible.
  const firstSlot = useCallback((): HTMLElement | null => {
    const first = tables.find((table) => slots.current.has(table.tableInstanceId));

    return first === undefined ? null : (slots.current.get(first.tableInstanceId) ?? null);
  }, [tables]);
  useGridFitHeight(firstSlot, !fullScreen, fitHost);

  // ⛔ T3-10: lazy tables were unreachable by keyboard — the placeholder had no focusable element,
  // so Tab passed by 90 slots, and the table had to be "opened" by scroll alone. Now the placeholder has a
  // "Load now" button: Tab (or Enter) mounts the grid, and the focus that the vanished placeholder had moves to
  // the table heading. Design decision: a button, not a Tab stop on the slot itself/a PageDown hack.
  const focusedPlaceholder = useRef<number | null>(null);

  const mountNow = (id: number): void => {
    setMounted((previous) => (previous.has(id) ? previous : new Set(previous).add(id)));
  };

  useEffect(() => {
    const id = focusedPlaceholder.current;
    if (id === null || !mounted.has(id)) return;

    focusedPlaceholder.current = null;
    focusSoon(slots.current.get(id)?.querySelector<HTMLElement>('[data-table-title]'), true);
  }, [mounted]);

  /**
   * Which slots to observe. `single`: only the selected one, not yet mounted, — it is the only one visible, and
   * the observer will mount it on the first tick (in the browser a slot in the viewport is seen at once).
   *
   * ⚠ Mounting here too goes through the observer, not unconditionally: "a grid — only for what is visible"
   * stays one promise for both modes (and `renderFeedback.test.tsx` holds it).
   */
  useEffect(() => {
    const candidates = single
      ? tables.filter((table) => table.tableInstanceId === selectedTableInstanceId)
      : tables;

    /*
     * ⚠ No `IntersectionObserver` (a very old browser) — we mount everything, as
     * #295 did. This is a deliberate degradation to the PREVIOUS, working behaviour, not
     * to an empty screen: the page stays usable, just expensive.
     */
    if (typeof IntersectionObserver === 'undefined') {
      if (candidates.some((table) => !mounted.has(table.tableInstanceId))) {
        setMounted((previous) => {
          const next = new Set(previous);
          for (const table of candidates) next.add(table.tableInstanceId);
          return next;
        });
      }

      return;
    }

    const observer = new IntersectionObserver(
      (entries) => {
        const appeared: number[] = [];

        for (const entry of entries) {
          if (!entry.isIntersecting) continue;

          const raw = entry.target.getAttribute(TableSlotAttribute);
          if (raw !== null) appeared.push(Number(raw));
        }

        if (appeared.length === 0) return;

        setMounted((previous) => {
          const next = new Set(previous);
          for (const id of appeared) next.add(id);

          // ⚠ The same set if nothing was added: otherwise every
          // observer firing would give a new `Set`, a new render and —
          // through the effect dependency below — a new observer. An endless loop
          // without any visible cause.
          return next.size === previous.size ? previous : next;
        });
      },
      { rootMargin: MountAheadMargin },
    );

    /*
     * ⚠ The observer is created ANEW on every change of `mounted` — and this is not
     * waste, but what makes the mechanism self-healing. Mounting
     * changes the layout (the grid skeleton is lower than the placeholder exactly until
     * the slice arrives); the new observer on its very first tick reports the
     * CURRENT intersection of all remaining slots — i.e. it picks up by itself those that
     * have come into the visible area due to this shift. The old one, created before the shift,
     * would stay silent about them until the next scroll.
     */
    for (const table of candidates) {
      if (mounted.has(table.tableInstanceId)) continue;

      const node = slots.current.get(table.tableInstanceId);
      if (node !== undefined) observer.observe(node);
    }

    return () => observer.disconnect();

    /*
     * ⚠ `tables` here must be STABLE between page renders — otherwise the
     * effect restarts on every render of it, and the observer's first message
     * is asynchronous, so the queue "created → destroyed → created" may
     * never deliver it. That is why `DocumentPage` memoizes the grouping
     * of sheets (`useMemo(groupBySheet…)`), and this is not cosmetic there either.
     */
  }, [tables, mounted, single, selectedTableInstanceId]);

  /**
   * A jump from a remark to a cell (`FR-5.6`, `cellNavigation.ts`).
   *
   * ⚠ The target is the FIRST table instance with the needed `tableDefId` on the active
   * sheet: a server remark is addressed by the table description, not the instance.
   * No table on the sheet — the request waits: the page is just switching the sheet, and
   * the new `tables` will arrive with the next render.
   */
  const navigation = useCellNavigation();
  const navigationTarget =
    navigation === null
      ? undefined
      : tables.find((table) =>
          navigation.tableInstanceId === undefined
            ? table.tableDefId === navigation.tableDefId
            : table.tableInstanceId === navigation.tableInstanceId,
        );

  /** A request whose slot has already been scrolled to: scrolling is one per click. */
  const scrolledFor = useRef<number | null>(null);

  useEffect(() => {
    if (navigation === null || navigationTarget === undefined) return;

    const id = navigationTarget.tableInstanceId;

    // ⚠ `single`: a remark in another table — select it first, otherwise the slot is hidden and
    // there is nothing to scroll to.
    if (single && id !== selectedTableInstanceId) onSelectTable?.(id);

    // ⛔ The target table's grid may not be mounted yet (far down
    // the sheet): the observer mounts it only after scrolling, and the smooth
    // page scroll passes by 90 placeholders not instantly. So we mount
    // explicitly, without waiting for the observer.
    if (!mounted.has(id)) {
      setMounted((previous) => (previous.has(id) ? previous : new Set(previous).add(id)));
    }

    if (scrolledFor.current !== navigation.seq) {
      scrolledFor.current = navigation.seq;
      const slot = slots.current.get(id);
      // ✎ fx-live-b70-meds AC-2: "Go to" from Issues (`keepPage`) does not scroll the page to the top of the table if its slot is already
      // in the window (+163…251 px on live): the grid scrolls to the cell itself. A slot outside the window — as before.
      const inView = navigation.keepPage === true && slot !== undefined && slot.getBoundingClientRect().top < window.innerHeight;
      if (!inView) slot?.scrollIntoView?.({ block: 'start', behavior: 'smooth' });
    }

    // A remark on the whole table: the slot is in view — the jump is complete.
    // The grid will finish the rest when it puts focus on the cell.
    if (navigation.rowKey === null) completeCellNavigation(navigation.seq);
  }, [navigation, navigationTarget, mounted, single, selectedTableInstanceId, onSelectTable]);

  return (
    <>
      {hasQueryClient && (
        <Suspense fallback={null}>
          <RequiredInputsPublisher documentId={documentId} periodKey={periodKey} tables={tables} mounted={mounted} />
        </Suspense>
      )}
      {tables.map((table) => {
        const id = table.tableInstanceId;
        const isMounted = mounted.has(id);
        const isSelected = id === selectedTableInstanceId;
        const ownPeriod = periodOfTable(table, periodKey);

        // ⚠ `single`: an unselected and unmounted table has no slot at all — in the DOM exactly
        // one visible table plus the hidden mounted ones.
        if (single && !isSelected && !isMounted) return null;
        const navigateTo =
          navigation !== null && navigation.rowKey !== null && navigationTarget === table
            ? navigation
            : null;

        return (
          <Stack
            key={id}
            gap="xs"
            ref={(node: HTMLDivElement | null) => {
              if (node === null) slots.current.delete(id);
              else slots.current.set(id, node);
            }}
            data-table-slot={id}
            data-table-mounted={isMounted}
            data-table-selected={single ? isSelected : undefined}
            // ⛔ Specifically the inline `minHeight`, not Mantine’s `mih`: the value is
            // a condition of the mechanism working (component comment), and it must be
            // visible and verifiable exactly where it is written.
            // ⛔ `single`: a hidden grid is `display: none`, not unmounted (edits, Undo).
            style={{
              minHeight: fullScreen ? 0 : TableSlotMinHeight,
              display: single && !isSelected ? 'none' : undefined,
            }}
          >
            {single ? (
              // Mockup: `.tablebar` — the tree toggle, the table number and name (`h2`).
              <Group gap="xs" wrap="nowrap" mih={28} className="ecr-tablebar">
                {titleStart}
                <Text component="h2" size="md" fw={600} data-table-title tabIndex={-1} truncate>
                  <Text span ff="monospace" size="xs" c="dimmed" mr="xs">
                    {tableNumber(table, tables)}
                  </Text>
                  {localized(table.tableNameL10n)}
                  <TableMonth table={table} periodKey={ownPeriod} />
                </Text>
                {/* ✎ TC: table chat - the "messages · new" counter in the heading (reads what the header button published). */}
                <TableChatBadge documentId={documentId} tableCode={table.tableCode} sheetCopyId={table.sheetCopyId ?? null} sheetCode={table.sheetCode} />
                {titleEnd}
              </Group>
            ) : (
              /* `tabIndex={-1}`: focus returns here when the placeholder that held it is replaced by the grid. */
              <Group gap="xs" wrap="nowrap">
                <Text fw={600} data-table-title tabIndex={-1}>
                  {localized(table.tableNameL10n)}
                  <TableMonth table={table} periodKey={ownPeriod} />
                </Text>
                <TableChatBadge documentId={documentId} tableCode={table.tableCode} sheetCopyId={table.sheetCopyId ?? null} sheetCode={table.sheetCode} />
              </Group>
            )}

            {isMounted ? (
              <GridOfTable
                pagePeriodKey={periodKey}
                byMonth={isByMonth(table)}
                documentId={documentId}
                tableInstanceId={id}
                tableDefId={table.tableDefId}
                sheetDefId={table.sheetDefId}
                sheetCopyId={table.sheetCopyId ?? null}
                sheetCode={table.sheetCode}
                tableCode={table.tableCode}
                periodKey={ownPeriod}
                periodEnd={ownPeriod === periodKey ? periodEnd : (table.shownPeriodEnd ?? null)}
                readOnly={readOnly}
                sheetState={sheetState}
                allowsDynamicRows={table.allowsDynamicRows}
                maxDynamicRows={table.maxDynamicRows}
                navigateTo={navigateTo}
                hidden={single && !isSelected}
              />
            ) : (
              <LazyTablePlaceholder
                onFocus={() => {
                  focusedPlaceholder.current = id;
                }}
                onLoad={() => {
                  focusedPlaceholder.current = id;
                  mountNow(id);
                }}
              />
            )}
          </Stack>
        );
      })}
    </>
  );
}

type GridOfTableProps = ComponentProps<typeof DocumentGrid> & { readonly pagePeriodKey: number; readonly byMonth: boolean };

/** A table of source events is looked at and changed by the state its sheet has in the month on the screen, not in the first month of the year. */
function GridOfTable({ pagePeriodKey, byMonth, ...grid }: GridOfTableProps): JSX.Element {
  return byMonth ? <GridOfMonth pagePeriodKey={pagePeriodKey} {...grid} /> : <DocumentGrid {...grid} />;
}

function GridOfMonth({ pagePeriodKey, sheetState, ...grid }: Omit<GridOfTableProps, 'byMonth'>): JSX.Element {
  const stateOfMonth = useSheetStateOfMonth(grid.documentId, grid.sheetDefId, pagePeriodKey, grid.sheetCopyId ?? null);

  return (
    <DocumentGrid {...grid} sheetState={stateOfMonth(grid.periodKey) ?? (grid.periodKey === pagePeriodKey ? sheetState : undefined)} ownMonth />
  );
}

/** F337: a table of source events shows one month of the year, so its heading always says which one, also when no other month has events. */
function TableMonth({ table, periodKey }: { readonly table: PageTable; readonly periodKey: number }): JSX.Element | null {
  const periodName = usePeriodName();
  if (!isByMonth(table)) return null;

  return (
    <Text span inherit data-table-month={periodKey} title={t('grid.monthTable.hint')}>
      {` · ${periodName(periodKey)}`}
    </Text>
  );
}

/**
 * Placeholder of a table that is not yet mounted (`X-39`).
 *
 * ⛔ Live on the stand: the document showed ~90 identical skeleton strips that
 * flickered without a single word — and read as "the page hung on
 * loading", though nothing was loading: the table was just not yet in view.
 * Now the strip is STATIC (the skeleton animation says "wait", but there is nothing to wait for) and
 * carries a caption of what will happen: the table will load when it is
 * scrolled to.
 *
 * ⛔ No height of its own: it fills what the slot reserves (`TableSlotMinHeight`, the lazy-mounting mechanism depends on that
 * height). A fixed `60vh` was taller than the reserve as soon as a line more stood above the tables (a returned document:
 * grid 269px, slot 429px, placeholder with its heading 459px), so the page moved by 30px when the grid came
 * (`e2e/lazyTables.spec.ts`). `12rem` is the smallest grid: it matters only at full screen, where the slot reserves nothing.
 */
export function LazyTablePlaceholder({
  onLoad,
  onFocus,
}: {
  /** Mounts the grid immediately (keyboard path, T3-10). Without it there is no button. */
  readonly onLoad?: () => void;
  /** Focus landed on the placeholder button. */
  readonly onFocus?: () => void;
} = {}): JSX.Element {
  return (
    <Box pos="relative" style={{ flexGrow: 1, minHeight: '12rem' }} data-testid="lazy-table-placeholder">
      <Skeleton height="100%" radius="sm" animate={false} style={{ position: 'absolute', inset: 0 }} />
      {/* ⚠ Theme text colour, not `dimmed`: pale on the grey skeleton strip would
          not reach AA. */}
      <Text size="sm" pos="absolute" top="var(--mantine-spacing-md)" left="var(--mantine-spacing-md)">
        {t('grid.tableLoadsOnScroll')}
      </Text>
      {onLoad !== undefined && (
        <Button
          variant="default"
          pos="absolute"
          top="calc(var(--mantine-spacing-md) + 2rem)"
          left="var(--mantine-spacing-md)"
          onFocus={onFocus}
          onClick={onLoad}
        >
          {t('grid.tableLoadNow')}
        </Button>
      )}
    </Box>
  );
}

// ✎ perf-missing-inputs-panel: the list publisher node — lazily (see `RequiredInputsPublisher.tsx`).
const RequiredInputsPublisher = lazyPart(() => import('./RequiredInputsPublisher').then((module) => ({ default: module.RequiredInputsPublisher })), PanelNotLoaded);
