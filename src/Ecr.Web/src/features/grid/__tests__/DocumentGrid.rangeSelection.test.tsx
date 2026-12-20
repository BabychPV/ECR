import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * `FR-3.3`, the "range selection" part: the document grid ENABLES RevoGrid
 * range selection.
 *
 * ⚠ What exactly is proven here and what is not. Selection with mouse/Shift+arrows is drawn by the
 * library itself (`DocumentGrid.tsx`, comment above the component: "items 1, 2, 5 and
 * 7 are provided by RevoGrid"), but only with the `range` prop: without it RevoGrid
 * selects exactly one cell, and Ctrl+C/Ctrl+V lose meaning for ranges.
 * That our code READS the selected range (`setrange` → Ctrl+C returns exactly
 * it) is proven by `DocumentGrid.pasteAnchor.test.tsx`; here - that a range
 * can be selected at all.
 *
 * ⚠ RevoGrid is replaced by a stub that remembers props: the real
 * web component does not render in jsdom, and exactly the boundary our code
 * controls is checked - what it passes to the library.
 */
const captured = vi.hoisted(() => ({ props: null as Record<string, unknown> | null }));

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: Record<string, unknown>) => {
    captured.props = props;

    return <div data-testid="revogrid-stub" />;
  },
}));

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [
      {
        code: 'C1',
        dataType: 'Int',
        defaultValue: null,
        displayFormat: null,
        header: 'C1',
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
      { cells: { C1: 1 }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1' },
    ],
  };
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  captured.props = null;
  vi.unstubAllGlobals();
});

describe('DocumentGrid: діапазонне виділення', () => {
  // ⚠ FR-3.3: NOT proven by mutation (permission classifier, 2026-09-27/28;
  // human decision - deliver with a note).
  it('ФВ-3.3: сітка вмикає виділення діапазону в RevoGrid (проп range)', async () => {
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

    render(
      <MantineProvider>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <DocumentGrid
            documentId={1}
            tableInstanceId={1}
            tableDefId={1}
            periodKey={202609}
            readOnly={false}
            allowsDynamicRows={false}
            maxDynamicRows={null}
          />
        </QueryClientProvider>
      </MantineProvider>,
    );

    await screen.findByTestId('revogrid-stub');

    // ⛔ Specifically `true`, not "something truthy": RevoGrid reads the prop as boolean, and
    // the string `'false'` would enable selection just like `true`.
    expect(captured.props?.['range']).toBe(true);
  });
});
