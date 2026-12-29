import { afterEach, describe, expect, it, vi } from 'vitest';
import { screen, within } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import type { TemplateTable } from '../ctorModel';
import { RowsTable } from '../RowsTable';

const row = (rowKey: string, unitId: number | null) => ({ id: 1, rowKey, label: rowKey, ordinal: 1, rowKind: 'Item', unitId });
const noop = (): void => undefined;

function show(rows: readonly unknown[], status = 200): ReturnType<typeof vi.fn> {
  const fetch = vi.fn(async () => new Response(JSON.stringify(status === 200 ? [{ id: 3, code: 'pct_vol', dimensionCode: 'Dimensionless' }] : { status, title: 'No' }), {
    status, headers: { 'Content-Type': 'application/json' },
  }));
  vi.stubGlobal('fetch', fetch);
  renderWithQuery(
    <RowsTable
      table={{ id: 1, rows } as unknown as TemplateTable} canEditStructure={false} reorderPending={false} deletingRowKey={null}
      onReorder={noop} onAdd={noop} onEdit={noop} onDelete={noop} onFormula={noop}
    />,
  );
  return fetch;
}

const line = (name: string): HTMLElement => screen.getByRole('row', { name: new RegExp(name) });

afterEach(() => vi.unstubAllGlobals());

/** F290: the unit of a row could be seen only by opening the row for editing. */
describe('the rows of a template table', () => {
  it('say their units as the unit catalogue does', async () => {
    show([row('CH4', 3), row('Note', null), row('Old', 99)]);

    expect(await within(line('CH4')).findByText('% vol')).toBeTruthy();
    expect(within(line('Note')).getByText('—')).toBeTruthy();
    expect(within(line('Old')).getByText('⟦grid.nameUnknown⟧')).toBeTruthy();
  });

  it('do not ask for the catalogue when no row has a unit', () => {
    expect(show([row('Note', null)])).not.toHaveBeenCalled();
  });

  it('a refused catalogue is not a wait without end', async () => {
    show([row('CH4', 3)], 403);
    expect(await within(line('CH4')).findByText('⟦grid.nameUnknown⟧')).toBeTruthy();
  });
});
