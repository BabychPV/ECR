import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import {
  SheetTables,
  TableSlotAttribute,
  TableSlotMinHeight,
} from '../SheetTables';

/**
 * Sheet grids mount on scroll, not all at once.
 *
 * ⛔ What is held closed here. A document of the actual size has 91 tables per
 * sheet (`Ecr.DataGen/DistributionProfile.cs`), while the operator sees one or
 * two at a time. Before this card `tables.map` mounted ALL 91 `DocumentGrid`s, and
 * each of them immediately went for its own slice - the heaviest regular request
 * in the system (`GetTableSliceHandler`, p95 budget 1.5 s at 500x60).
 *
 * ⛔ WHY THREE CHECKS HERE, NOT ONE. The mechanism breaks in three different
 * ways, and each of them looks like working code:
 *   1. mount everything at once - then lazy is lazy only in words;
 *   2. give the placeholder zero (or small) height - then 91 slots collapse into
 *      one screen, the observer sees them all and everything mounts again; this
 *      mistake is the most common in this pattern, and from outside it is NOT VISIBLE;
 *   3. unmount what scrolled away - then unsaved edits, Undo/Redo history and
 *      selection silently die, and scrolling back costs
 *      another slice request.
 *
 * ⚠ `DocumentGrid` is replaced: what is checked here is the mounting DECISION, not
 * the grid. The real `DocumentGrid` pulls in `RevoGrid` and goes for a slice - so
 * the check would measure someone else's behaviour and fail for someone else's reasons.
 *
 * ⚠ The observer is replaced too - precisely because the stub from `src/test/setup.ts`
 * is inert by construction: jsdom has no layout, and "what is visible" is not defined
 * there at all. The test itself sets the intersection event, by name.
 */
vi.mock('@/features/grid/DocumentGrid', () => ({
  DocumentGrid: ({ tableInstanceId }: { tableInstanceId: number }) => (
    <div data-testid={`grid-${String(tableInstanceId)}`} />
  ),
}));

/** How many tables in a document of the actual size. */
const TablesPerSheet = 91;

interface ObserverProbe {
  readonly observed: () => Element[];
  /** Notifies observers that nodes with these `tableInstanceId`s appeared. */
  readonly appear: (ids: readonly number[]) => void;
  readonly disconnects: () => number;
}

/**
 * A replacement for `IntersectionObserver` driven by the test.
 *
 * ⚠ There can be several live instances: the component creates an observer
 * ANEW on every change of the mounted set (this is how it picks up slots that moved
 * into the visible area after a layout shift). So `appear` sends the event to all
 * live ones - the same as a browser would.
 */
function installObserver(): ObserverProbe {
  const live = new Set<{ targets: Set<Element>; notify: IntersectionObserverCallback }>();
  let disconnects = 0;

  class FakeObserver {
    private readonly targets = new Set<Element>();
    private readonly entry: { targets: Set<Element>; notify: IntersectionObserverCallback };

    constructor(private readonly callback: IntersectionObserverCallback) {
      this.entry = { targets: this.targets, notify: this.callback };
      live.add(this.entry);
    }

    observe(target: Element): void {
      this.targets.add(target);
    }

    unobserve(target: Element): void {
      this.targets.delete(target);
    }

    disconnect(): void {
      disconnects += 1;
      this.targets.clear();
      live.delete(this.entry);
    }

    takeRecords(): IntersectionObserverEntry[] {
      return [];
    }
  }

  vi.stubGlobal('IntersectionObserver', FakeObserver);

  return {
    observed: () => [...new Set([...live].flatMap((entry) => [...entry.targets]))],
    disconnects: () => disconnects,
    appear: (ids) => {
      const wanted = new Set(ids.map(String));

      act(() => {
        for (const entry of [...live]) {
          const hits = [...entry.targets].filter((target) =>
            wanted.has(target.getAttribute(TableSlotAttribute) ?? ''),
          );

          if (hits.length === 0) continue;

          entry.notify(
            hits.map(
              (target) => ({ target, isIntersecting: true }) as unknown as IntersectionObserverEntry,
            ),
            null as unknown as IntersectionObserver,
          );
        }
      });
    },
  };
}

/**
 * `tableInstanceId` of a table by ordinal number.
 *
 * ⚠ A separate function, not `tables[i].tableInstanceId`: under
 * `noUncheckedIndexedAccess` every such access would have to be unwrapped with `!`
 * or an `undefined` check, and the test itself would read worse than what it
 * verifies.
 */
function idAt(index: number): number {
  return 1000 + index;
}

function tableFixture(index: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'S1',
    sheetDefId: 1,
    sheetNameL10n: { values: { en: 'Sheet' } },
    sheetOrdinal: 1,
    tableCode: `T${String(index)}`,
    tableDefId: index,
    tableInstanceId: idAt(index),
    tableNameL10n: { values: { en: `Table ${String(index)}` } },
    tableOrdinal: index,
  } as DocumentTableDto;
}

const tables = Array.from({ length: TablesPerSheet }, (_, index) => tableFixture(index));

function renderSheet(): void {
  render(
    <MantineProvider>
      <SheetTables documentId={7} periodKey={202609} periodEnd={null} readOnly={false} tables={tables} />
    </MantineProvider>,
  );
}

describe('SheetTables монтує сітки за прокруткою', () => {
  let probe: ObserverProbe;

  beforeEach(() => {
    probe = installObserver();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('до першої появи слота не монтує ЖОДНОЇ сітки, але показує всі заголовки', () => {
    renderSheet();

    // ⛔ Exactly zero, not "fewer than 91": until the observer has said something is
    // visible, nothing is visible, and any mounted grid here is
    // a slice request nobody asked for.
    expect(document.querySelectorAll('[data-testid^="grid-"]')).toHaveLength(0);

    // ⚠ Headers, on the contrary, ALL of them: otherwise scrolling a page of placeholders
    // is pointless, and the document size is not visible from the screen.
    expect(screen.getAllByText(/^Table \d+$/)).toHaveLength(TablesPerSheet);

    // ⚠ There is a slot for every table (the page size is visible) and each one is observed.
    expect(document.querySelectorAll(`[${TableSlotAttribute}]`)).toHaveLength(TablesPerSheet);
    expect(probe.observed()).toHaveLength(TablesPerSheet);
  });

  /**
   * ⛔ `X-39`: live - ~90 identical flickering stripes without a word, which
   * read as "the page hung". The placeholder says what will happen and does not
   * flicker: there is nothing to wait for until the table is scrolled to.
   */
  it('кожна ще не змонтована таблиця каже, що завантажиться при прокрутці, і не мерехтить', () => {
    renderSheet();

    const placeholders = screen.getAllByTestId('lazy-table-placeholder');
    expect(placeholders).toHaveLength(TablesPerSheet);

    for (const placeholder of placeholders) {
      expect(placeholder.textContent).toContain('grid.tableLoadsOnScroll');
      expect(placeholder.querySelector('[data-animate="true"]')).toBeNull();
    }
  });

  it('кожен слот тримає висоту сітки — інакше всі 91 були б видні одразу', () => {
    renderSheet();

    const slots = [...document.querySelectorAll<HTMLElement>(`[${TableSlotAttribute}]`)];

    // ⛔ This is exactly that "most common mistake of the pattern": placeholders of zero
    // height stack into one screen, the observer reports all 91
    // at once - and the lazy page behaves as non-lazy, giving no sign.
    expect(slots).not.toHaveLength(0);
    for (const slot of slots) {
      expect(slot.style.minHeight).toBe(TableSlotMinHeight);
    }
  });

  /*
   * Run 50966522566: with one more status line above the tables (a returned document) the grid height fell to 269px, the slot reserved
   * 429px, but the placeholder was a fixed `60vh` (432px + the heading = 459px) and made the EMPTY slot taller than the mounted one.
   * The placeholder takes the room the slot reserves; it never adds a height of its own.
   */
  it('заглушка займає місце, яке резервує слот, і не має власної висоти', () => {
    renderSheet();

    for (const placeholder of screen.getAllByTestId('lazy-table-placeholder')) {
      expect(placeholder.style.flexGrow).toBe('1');
      expect(placeholder.innerHTML).not.toMatch(/\d(vh|dvh)/);
      expect(placeholder.querySelector<HTMLElement>('.mantine-Skeleton-root')?.style.position).toBe('absolute');
    }
  });

  it('монтує рівно ті таблиці, які з\'явилися, і не чіпає решти', () => {
    renderSheet();

    probe.appear([idAt(0), idAt(1)]);

    expect(screen.getByTestId(`grid-${String(idAt(0))}`)).toBeDefined();
    expect(screen.getByTestId(`grid-${String(idAt(1))}`)).toBeDefined();
    expect(document.querySelectorAll('[data-testid^="grid-"]')).toHaveLength(2);

    // ⚠ The slot of a mounted table is no longer observed: it has done its job.
    expect(probe.observed()).toHaveLength(TablesPerSheet - 2);

    // ⛔ Exactly these selectors are used to count mounted grids by the measurement on the live stand
    // (`e2e/lazyTables.spec.ts`). React renders a boolean `data-*` value as a
    // string - but if that ever changes, the measurement would silently start counting
    // zero and print "laziness is perfect". Let it fail HERE and immediately.
    expect(document.querySelectorAll('[data-table-mounted="true"]')).toHaveLength(2);
    expect(document.querySelectorAll('[data-table-mounted="false"]')).toHaveLength(
      TablesPerSheet - 2,
    );
  });

  it('змонтована сітка лишається змонтованою, коли видно вже інші таблиці', () => {
    renderSheet();

    probe.appear([idAt(0)]);
    probe.appear([idAt(50)]);

    // ⛔ The first grid does NOT disappear. It holds what exists nowhere else:
    // unsaved edits, confirmed values, Undo/Redo history (>=50
    // steps - `B21` §12), selection. Unmounting would throw this away silently.
    expect(screen.getByTestId(`grid-${String(idAt(0))}`)).toBeDefined();
    expect(screen.getByTestId(`grid-${String(idAt(50))}`)).toBeDefined();
    expect(document.querySelectorAll('[data-testid^="grid-"]')).toHaveLength(2);
  });

  it('повторна поява вже змонтованої таблиці не перезапускає спостереження без кінця', () => {
    renderSheet();

    probe.appear([idAt(0)]);
    const afterFirst = probe.disconnects();

    // ⚠ The same table a second time: the mounted set does not change, hence
    // the state does not change either - and without this condition every observer
    // firing would produce a new `Set`, a new render and a new observer, in a loop.
    probe.appear([idAt(0)]);

    expect(probe.disconnects()).toBe(afterFirst);
    expect(document.querySelectorAll('[data-testid^="grid-"]')).toHaveLength(1);
  });
});
