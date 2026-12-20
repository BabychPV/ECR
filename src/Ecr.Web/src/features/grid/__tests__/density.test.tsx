import { readFileSync } from 'node:fs';
import path from 'node:path';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { applyDensity, RowHeightVar, setDensity } from '@/shared/theme/preferences';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * `UI-03`: the document grid reads the same density variable as the tables.
 *
 * ⛔ Why this cannot be checked the same way as a table. RevoGrid VIRTUALIZES
 * the view: it itself computes how many rows fit and by how many pixels to
 * shift the canvas, and takes the row height as a number (`rowSize`). A height set
 * by style bypassing `rowSize` would shift what is drawn relative to what the library
 * considers visible — the cell under the cursor would not be the one that
 * receives input. So the grid reads `--ecr-row-height` through `useRowHeight()`, and
 * the proof is the number that reached the `<revo-grid>` element itself.
 *
 * ⚠ The `@revolist/react-datagrid` wrapper passes the numeric prop TWICE: as the
 * `row-size` attribute at render and as the `rowSize` property in `componentDidUpdate`.
 * Both are checked — the attribute is visible in the DOM, the property is read by the
 * library itself, and they must not diverge.
 *
 * ⛔ The expected number is NOT hardcoded in the test: it is taken from the cascade by the same
 * reading as in the table, and first checked for format. Otherwise
 * "no variable" would silently read as "height is right" — the same trap
 * that already struck in `expectFocusRing`.
 */

const TokensCss = readFileSync(
  path.resolve(process.cwd(), 'src/shared/theme/tokens.css'),
  'utf8',
);

function loadTokens(): void {
  const style = document.createElement('style');
  style.dataset['ecrTestTokens'] = 'true';
  style.textContent = TokensCss;
  document.head.append(style);
}

function rowHeightVarPx(): number {
  const raw = getComputedStyle(document.documentElement).getPropertyValue(RowHeightVar).trim();

  expect(
    raw,
    `${RowHeightVar} не оголошена в каскаді: сітці не було б з чого взяти висоту.`,
  ).toMatch(/^\d+(?:\.\d+)?px$/);

  return Number.parseFloat(raw);
}

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202601,
    tableInstanceId: 1,
    columns: [
      {
        code: 'C1',
        dataType: 'Decimal',
        defaultValue: null,
        displayFormat: null,
        header: 'Колонка 1',
        id: 1,
        isReadOnly: false,
        isRequired: false,
        isRequiredByMethodology: false,
        lookupRegistryDefId: null,
        ordinal: 0,
        unitId: null,
        unitSymbol: null,
      },
    ],
    rows: [
      {
        cells: { C1: 1 },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowKind: 'Item',
        rowVersion: 'v1',
      },
    ],
  };
}

function stubSliceFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify(sliceFixture()), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    ),
  );
}

async function showGrid(): Promise<Element> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={202601}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );

  // ⚠ First wait until the slice arrives and `AsyncBoundary` renders the screen:
  // until then there is no `<revo-grid>` in the DOM at all.
  await waitFor(() => {
    expect(document.querySelector('revo-grid'), 'сітка не змонтувалася').not.toBeNull();
  });

  return document.querySelector('revo-grid') as Element;
}

/**
 * Row height as the library ITSELF sees it: the attribute in the markup and
 * the property on the element.
 */
function gridRowSize(grid: Element): { attribute: string | null; property: unknown } {
  return {
    attribute: grid.getAttribute('row-size'),
    property: (grid as Element & { rowSize?: unknown }).rowSize,
  };
}

/** Switches density exactly as the profile menu does. */
function switchDensity(value: 'compact' | 'comfortable'): void {
  act(() => {
    setDensity(value);
    applyDensity(value);
  });
}

afterEach(() => {
  cleanup();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();

  for (const style of document.querySelectorAll('style[data-ecr-test-tokens]')) style.remove();
  delete document.documentElement.dataset['ecrDensity'];

  setDensity('compact');
});

describe('UI-03: перемикання щільності змінює висоту рядка СІТКИ', () => {
  it('rowSize сітки йде за --ecr-row-height, а не за зашитим числом', async () => {
    loadTokens();
    stubSliceFetch();
    switchDensity('compact');

    const grid = await showGrid();

    const compact = rowHeightVarPx();
    expect(gridRowSize(grid)).toEqual({ attribute: String(compact), property: compact });

    switchDensity('comfortable');

    const comfortable = rowHeightVarPx();

    // ⛔ This is exactly where a hardcoded `rowSize` fails: the variable's number moved, while the grid
    // stayed where it was.
    expect(gridRowSize(grid)).toEqual({ attribute: String(comfortable), property: comfortable });

    // ⚠ And separately — that the numbers really differ: both assertions coinciding on one and
    // the same number would prove nothing.
    expect(comfortable).toBeGreaterThan(compact);
  });

  it('шкура RevoGrid лишається compact на обох щільностях', async () => {
    loadTokens();
    stubSliceFetch();
    switchDensity('compact');

    const grid = await showGrid();
    expect(grid.getAttribute('theme')).toBe('compact');

    switchDensity('comfortable');

    // ⛔ The RevoGrid `theme` is a SKIN (font `Nunito`, caps header, hardcoded
    // `#000`/`#f8f9fa` in `theme=default`), not density. Switching it together
    // with the row height would mean changing the font and header colors — and falling
    // out from under the contrast guard built exactly for `[theme=compact]`
    // (`gridCellContrast.test.ts`). Density is `rowSize`.
    expect(grid.getAttribute('theme')).toBe('compact');
  });
});
