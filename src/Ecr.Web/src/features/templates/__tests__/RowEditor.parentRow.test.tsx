import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { theme } from '@/shared/theme/theme';
import { RowEditor } from '@/features/templates/RowEditor';
import { TableEditor } from '@/features/templates/TableEditor';
import { emptyRowDraft } from '@/features/templates/row';
import type { TableDraft } from '@/features/templates/table';

/**
 * ✎ P-1206-FULL-UI-PASS, G3 у дизайнері шаблону:
 *   — B-13: «Parent row» — список рядків таблиці, а не вільний текст ключа;
 *   — B-09: розкладка й спосіб рядків таблиці — `Select` Mantine, а не рідний `<select>`.
 * Мутація (локально): повернути `TextInput` для батьківського рядка — опцій немає, перший випадок червоний.
 */
afterEach(cleanup);

function Providers({ children }: { children: ReactNode }): ReactNode {
  return (
    <MantineProvider theme={theme}>
      <QueryClientProvider client={new QueryClient()}>{children}</QueryClientProvider>
    </MantineProvider>
  );
}

const Rows = [
  { rowKey: 'R1', label: 'Boilers' },
  { rowKey: 'R2', label: 'Flares' },
  { rowKey: 'R3', label: null },
];

describe('Дизайнер: списки замість рідних select і вільного тексту', () => {
  it('B-13: батьківський рядок обирається зі списку рядків таблиці, сам рядок у списку не пропонується', () => {
    const onChange = vi.fn();
    const draft = { ...emptyRowDraft(4), rowKey: 'R2' };
    render(
      <Providers>
        <RowEditor draft={draft} disabled={false} saving={false} onChange={onChange} onSubmit={vi.fn()} onCancel={vi.fn()} parentRows={Rows} />
      </Providers>,
    );

    fireEvent.click(screen.getByRole('textbox', { name: /rows\.parentRowKey/ }));
    expect(screen.getAllByRole('option').map((option) => option.textContent)).toEqual(['Boilers (R1)', 'R3']);

    fireEvent.click(screen.getByRole('option', { name: 'Boilers (R1)' }));
    expect(onChange).toHaveBeenLastCalledWith(expect.objectContaining({ parentRowKey: 'R1' }));
  });

  it('fx-native-selects-rest AC-2: нащадки рядка (прямі й далекі) не пропонуються — цикл неможливий', () => {
    const draft = { ...emptyRowDraft(4), rowKey: 'R1' };
    const rows = [
      { rowKey: 'R1', label: 'Boilers', parentRowKey: null },
      { rowKey: 'R2', label: 'Flares', parentRowKey: 'R1' },
      { rowKey: 'R3', label: 'Pilots', parentRowKey: 'R2' },
      { rowKey: 'R4', label: 'Other', parentRowKey: null },
    ];
    render(
      <Providers>
        <RowEditor draft={draft} disabled={false} saving={false} onChange={vi.fn()} onSubmit={vi.fn()} onCancel={vi.fn()} parentRows={rows} />
      </Providers>,
    );

    fireEvent.click(screen.getByRole('textbox', { name: /rows\.parentRowKey/ }));
    expect(screen.getAllByRole('option').map((option) => option.textContent)).toEqual(['Other (R4)']);
  });

  it('B-13: ключ батька, якого вже немає серед рядків, лишається видимим і знімається', () => {
    const draft = { ...emptyRowDraft(4), rowKey: 'R9', parentRowKey: 'GONE' };
    render(
      <Providers>
        <RowEditor draft={draft} disabled={false} saving={false} onChange={vi.fn()} onSubmit={vi.fn()} onCancel={vi.fn()} parentRows={Rows} />
      </Providers>,
    );

    expect(screen.getByRole('textbox', { name: /rows\.parentRowKey/ })).toHaveProperty('value', 'GONE');
  });

  it('B-09: розкладка таблиці — Select Mantine (не рідний select)', () => {
    const onChange = vi.fn();
    const draft = {
      isNew: true,
      code: 'T1',
      nameL10n: { en: 'Table' },
      layoutKind: 'Static',
      rowMode: 'Fixed',
      maxDynamicRows: null,
      ordinal: 1,
    } as unknown as TableDraft;
    const { container } = render(
      <Providers>
        <TableEditor draft={draft} disabled={false} saving={false} onChange={onChange} onSubmit={vi.fn()} onCancel={vi.fn()} />
      </Providers>,
    );

    expect(container.querySelector('select')).toBeNull();
    fireEvent.click(screen.getByRole('textbox', { name: /tableDef\.rowMode/ }));
    fireEvent.click(screen.getByRole('option', { name: /tableDef\.rowModeDynamic/ }));
    expect(onChange).toHaveBeenLastCalledWith(expect.objectContaining({ rowMode: 'Dynamic' }));
  });
});
