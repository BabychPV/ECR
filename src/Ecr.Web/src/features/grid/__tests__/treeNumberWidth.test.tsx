import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { DocumentTableDto, TemplateStructureDto } from '@/api/types';
import { CtorTree } from '@/features/templates/ctor/CtorTree';
import { TableNavigator } from '../TableNavigator';
import { buildTableTree } from '../tableTreeModel';

/** C09: the column of the numbers is as wide as the longest number of the whole list, so it does not jump with a filter or an opened sheet. */
afterEach(cleanup);

const width = (): string => screen.getByRole('tree').style.getPropertyValue('--ecr-tnav-no-ch');
const names = (en: string): { values: Record<string, string> } => ({ values: { en } });

it('list of tables of a document: the last place decides, also while the list is filtered', () => {
  const tables = Array.from({ length: 120 }, (_v, index) => ({
    sheetCode: 'S1', sheetDefId: 1, tableCode: `T${String(index)}`, tableDefId: index, tableInstanceId: 100 + index, tableNameL10n: names(`Unit ${String(index)}`), tableOrdinal: index,
  }) as unknown as DocumentTableDto);
  render(
    <MantineProvider>
      <TableNavigator id="nav" items={buildTableTree(tables, undefined)} selectedTableInstanceId={100} onSelect={vi.fn()} />
    </MantineProvider>,
  );
  expect(width()).toBe('3');

  fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'Unit 5' } });
  expect(width()).toBe('3');
});

it('tree of the template builder: "12.100" decides while its sheet is still closed', () => {
  const sheets = Array.from({ length: 12 }, (_v, s) => ({
    id: s, code: `S${String(s)}`, ordinal: s, nameL10n: names(`Sheet ${String(s)}`), isVisible: true,
    tables: Array.from({ length: s === 11 ? 100 : 1 }, (_t, n) => ({ id: s * 1000 + n, code: `T${String(s)}_${String(n)}`, ordinal: n, nameL10n: names(`Unit ${String(n)}`) })),
  }));
  render(
    <MantineProvider>
      <CtorTree id="tree" structure={{ sheets } as unknown as TemplateStructureDto} version="1.0.0.0" selected={{ kind: 'root' }} onSelect={vi.fn()} />
    </MantineProvider>,
  );
  expect(width()).toBe('6');
});
