import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { theme } from '@/shared/theme/theme';
import type { components } from '@/api/schema';
import { RowEditor } from '@/features/templates/RowEditor';
import { emptyRowDraft, rowBody, rowDraftOf, type RowDefDto } from '@/features/templates/row';

/** F82: in a table with components in rows only the row can say in what unit its numbers are, so the person sets it in the row. */
type TemplateRowDto = components['schemas']['TemplateRowDto'];

const Methane = {
  rowKey: 'CH4', label: 'Methane', ordinal: 1, rowKind: 'Item', parentRowKey: null, isReadOnly: false, unitId: 3,
} as unknown as TemplateRowDto;

function renderEditor(status = 200): ReturnType<typeof vi.fn> {
  const units = [
    { id: 3, code: 'pct_vol', dimensionCode: 'Dimensionless' },
    { id: 4, code: 'kg_per_m3', dimensionCode: 'Density' },
  ];
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify(status === 200 ? units : { status, title: 'Refused' }), {
      status,
      headers: { 'Content-Type': 'application/json' },
    })),
  );
  const onChange = vi.fn();
  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <RowEditor draft={rowDraftOf(Methane)} disabled={false} saving={false} onChange={onChange} onSubmit={vi.fn()} onCancel={vi.fn()} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  return onChange;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('RowEditor: unit of the row', () => {
  it('shows the unit of the row and takes another one', async () => {
    const onChange = renderEditor();

    const unit = await screen.findByRole<HTMLInputElement>('textbox', { name: /rows\.unit/ });
    expect(unit.value).toBe('% vol (⟦units.dim.Dimensionless⟧)');
    fireEvent.click(unit);
    fireEvent.click(await screen.findByRole('option', { name: 'kg/m³ (Density)' }));
    expect(onChange).toHaveBeenLastCalledWith(expect.objectContaining({ unitId: 4 }));
  });

  it('is found by the code that formulas use', async () => {
    renderEditor();

    const unit = await screen.findByRole<HTMLInputElement>('textbox', { name: /rows\.unit/ });
    fireEvent.click(unit);
    fireEvent.change(unit, { target: { value: 'kg_per_m3' } });
    expect(await screen.findByRole('option', { name: 'kg/m³ (Density)' })).toBeTruthy();
    expect(screen.getAllByRole('option')).toHaveLength(1);
  });

  it('says that the catalogue could not be read instead of an empty list', async () => {
    renderEditor(500);

    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(screen.queryByRole('textbox', { name: /rows\.unit/ })).toBeNull();
  });

  it('goes to the server as it is; no unit as zero, which removes it', () => {
    expect(rowBody(rowDraftOf(Methane)).unitId).toBe(3);
    expect(rowBody({ ...rowDraftOf(Methane), unitId: null }).unitId).toBe(0);
    expect(rowBody(emptyRowDraft(1)).unitId).toBe(0);
  });

  it('is taken from the answer of the last save', () => {
    const saved = { ...Methane, labelL10n: { values: { en: 'Methane' } }, unitId: 4 } as unknown as RowDefDto;

    expect(rowDraftOf(Methane, saved).unitId).toBe(4);
  });
});
