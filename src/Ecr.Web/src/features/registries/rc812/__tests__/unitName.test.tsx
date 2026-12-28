import type { ReactElement } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { UnitRef } from '@/api/types';
import type { RegistryRow } from '@/features/registries/rows/api';
import { testTheme } from '@/test/render';
import { CellEditor } from '../CellEditor';
import EntryHistoryLog from '../EntryHistoryLog';
import { RegistryDataGrid } from '../RegistryDataGrid';
import type { RegistryField } from '../rowModel';

/** F310: the server names a unit of a registry entry by its code; the page shows the name the unit has everywhere. Invented data only. */
const Units = [
  { id: 1, code: 't', dimensionCode: 'Mass' },
  { id: 2, code: 'tonne_uk', dimensionCode: 'Mass', symbolL10n: { en: 't' } },
  { id: 3, code: 'kg_per_m3', dimensionCode: 'MassPerVolume' },
] as unknown as UnitRef[];
const Field = { id: 9, code: 'UOM', dataType: 'Unit', isRequired: false, nameL10n: { values: { en: 'Unit' } } } as unknown as RegistryField;
const row = (id: number, value: string, display: string) =>
  ({ id, code: `E${String(id)}`, display: `Entry ${String(id)}`, version: 'v', values: { UOM: { value, display, unit: null } } }) as unknown as RegistryRow;

function show(node: ReactElement): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
  client.setQueryData(queryKeys.units.all(), Units);
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>{node}</QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => vi.unstubAllGlobals());

describe('a unit in a registry', () => {
  it('cell: the symbol, with the code only where two units share it; a unit that is not in the list stays its code', () => {
    const nothing = vi.fn();
    show(
      <RegistryDataGrid
        caption="Entries" fields={[Field]} totalCount={3} readOnly manualCode={false} problems={new Map()} duplicates={new Map()} asOf={null}
        rows={[row(1, '3', 'kg_per_m3'), row(2, '2', 'tonne_uk'), row(3, '77', 'old_unit')].map((item) => ({ rowKey: `e:${String(item.id)}`, row: item, draft: undefined }))}
        lookupCodeOf={() => null} onEdit={nothing} onEditCode={nothing} onToggleDelete={nothing} onOpen={nothing} onAddRow={nothing} onPaste={nothing}
      />,
    );

    expect(screen.getByText('kg/m³')).toBeTruthy();
    expect(screen.getByText('t [tonne_uk]')).toBeTruthy();
    expect(screen.getByText('old_unit')).toBeTruthy();
  });

  it('its list offers the same names', () => {
    show(<CellEditor field={Field} label="Unit, row 1" value="3" display="kg/m³" lookupCode={null} asOf={null} onCommit={vi.fn()} onCancel={vi.fn()} />);

    expect(screen.getAllByRole('option', { hidden: true }).map((option) => option.textContent)).toEqual(['t [t]', 't [tonne_uk]', 'kg/m³']);
  });

  it('the log of changes says it too', async () => {
    const change = { at: '2026-01-02T00:00:00Z', kind: 'value', field: 'UOM', oldValue: '2', oldDisplay: 'tonne_uk', newValue: '3', newDisplay: 'kg_per_m3', byUserId: 1, byDisplayName: 'A. Person' };
    vi.stubGlobal('fetch', vi.fn(async () =>
      new Response(JSON.stringify({ items: [change], nextCursor: null, totalCount: null }), { status: 200, headers: { 'Content-Type': 'application/json' } })));
    show(<EntryHistoryLog registryCode="UNITS" entryId={1} fields={[Field]} />);

    await waitFor(() => expect(screen.getByText('t [tonne_uk]')).toBeTruthy());
    expect(screen.getByText('kg/m³')).toBeTruthy();
  });
});
