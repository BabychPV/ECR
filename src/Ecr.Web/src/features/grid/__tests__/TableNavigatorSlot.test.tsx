import { expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import { TableNavigator } from '../TableNavigatorSlot';
import { buildTableTree } from '../tableTreeModel';

vi.mock('@/features/grid/TableNavigator', () => Promise.reject(new Error('offline')));

/** The panel of tables is a lazy part of the grid. It cannot be loaded: a person still gets to every table of the sheet. */
it('without its content the panel lists the tables by name and opens them', async () => {
  const tables = ['Boilers', 'Flares'].map(
    (name, index) =>
      ({ sheetCode: 'S1', sheetDefId: 1, tableCode: `T${String(index)}`, tableDefId: index, tableInstanceId: 100 + index, tableNameL10n: { values: { en: name } }, tableOrdinal: index }) as unknown as DocumentTableDto,
  );
  const onSelect = vi.fn();
  render(
    <MantineProvider>
      <TableNavigator id="nav" items={buildTableTree(tables, undefined)} selectedTableInstanceId={100} onSelect={onSelect} />
    </MantineProvider>,
  );

  expect(screen.getByTestId('table-navigator').getAttribute('aria-busy')).toBe('true');
  fireEvent.click(await screen.findByRole('button', { name: 'Flares' }));
  expect(onSelect).toHaveBeenCalledWith(101);
  expect(screen.getByRole('button', { name: 'Boilers' }).getAttribute('aria-current')).toBe('true');
});
