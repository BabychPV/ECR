import type { ReactElement } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { ColumnDefPicker } from '@/features/methodologies/ColumnDefPicker';
import { CellEditor } from '../CellEditor';
import type { RegistryField } from '../rowModel';

/**
 * ✎ integ-fx-grid-requests AC-6 (огляд menus-header): серверні списки (`filter` повертає все, `data` від сервера) — Enter на
 * підсвіченому ЧИННОМУ значенні не знімає його (Mantine за замовчуванням знімає: `allowDeselect`). Очищення — лише хрестиком.
 * ⛔ Мутаційний доказ: прибери `allowDeselect={false}` у `ColumnDefPicker` / `LookupEditor` — відповідний тест червоніє.
 */
vi.mock('@/features/registries/rc812/data', async (original) => ({
  ...(await original<typeof import('@/features/registries/rc812/data')>()),
  useLookupOptions: () => ({ data: { items: [{ id: 5, code: 'KZ', display: 'Kazakhstan' }] }, isFetching: false }),
}));

afterEach(() => {
  vi.unstubAllGlobals();
});

const wrap = (node: ReactElement) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>{node}</QueryClientProvider>
    </MantineProvider>,
  );
};

describe('allowDeselect={false} на серверних списках', () => {
  it('ColumnDefPicker: повторний вибір чинної колонки не скидає її до 0', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        new Response(
          JSON.stringify({ part: null, items: [{ id: 6017, code: 'EMISSION', headerL10n: { values: { en: 'Emission' } }, tableDefId: 1, tableCode: 'T', sheetDefId: 1, sheetCode: 'S', templateVersionId: 1 }] }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )),
    );
    const onChange = vi.fn();
    wrap(<ColumnDefPicker label="Column" description="d" disabled={false} value={6017} currentLabel="EMISSION · T" onChange={onChange} />);

    const input = await screen.findByLabelText<HTMLInputElement>('Column');
    await waitFor(() => expect(input.value).toBe('EMISSION · T'));
    fireEvent.click(input);
    const option = await screen.findByRole('option', { name: /Emission/ });
    fireEvent.click(option);

    expect(onChange).not.toHaveBeenCalled();
  });

  it('LookupEditor (комірка довідника): клік/Enter по чинному значенню не очищає комірку', async () => {
    const onCommit = vi.fn();
    const field = { dataType: 'Lookup' } as unknown as RegistryField;
    wrap(<CellEditor field={field} label="Country" value="5" display="Kazakhstan (KZ)" lookupCode="countries" asOf={null} onCommit={onCommit} onCancel={vi.fn()} />);

    const option = await screen.findByRole('option', { name: /Kazakhstan/ });
    fireEvent.click(option);

    expect(onCommit).not.toHaveBeenCalled();
  });
});
