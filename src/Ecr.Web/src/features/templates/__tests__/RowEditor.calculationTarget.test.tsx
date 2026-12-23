import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { theme } from '@/shared/theme/theme';
import type { components } from '@/api/schema';
import { RowEditor } from '@/features/templates/RowEditor';
import { emptyRowDraft, rowBody, rowDraftOf, type RowDefDto, type RowDraft } from '@/features/templates/row';

/**
 * Review of #1505: publishing refuses a calculated row without a formula target, so the person must be able to set it in the
 * row editor, not only through the API.
 */
type TemplateRowDto = components['schemas']['TemplateRowDto'];

afterEach(cleanup);

const Calculated = {
  rowKey: 'Calc.Total',
  label: 'Total',
  ordinal: 3,
  rowKind: 'Item',
  parentRowKey: null,
  isReadOnly: false,
  calculationRole: 'Calculated',
  calculationTarget: 'Total',
} as unknown as TemplateRowDto;

function renderEditor(draft: RowDraft, onChange = vi.fn(), disabled = false): typeof onChange {
  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={new QueryClient()}>
        <RowEditor draft={draft} disabled={disabled} saving={false} onChange={onChange} onSubmit={vi.fn()} onCancel={vi.fn()} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  return onChange;
}

const field = (): HTMLInputElement | null => screen.queryByRole<HTMLInputElement>('textbox', { name: /rows\.calculationTarget/ });

describe('RowEditor: formula target of a calculated row', () => {
  it('shows the target of a calculated row and changes it', () => {
    const onChange = renderEditor(rowDraftOf(Calculated));

    expect(field()?.value).toBe('Total');
    fireEvent.change(field()!, { target: { value: 'Sum' } });
    expect(onChange).toHaveBeenLastCalledWith(expect.objectContaining({ calculationTarget: 'Sum' }));
  });

  it.each([null, undefined, 'None'])('has no field for a row that is not calculated (%s)', (calculationRole) => {
    renderEditor(rowDraftOf({ ...Calculated, calculationRole } as unknown as TemplateRowDto));

    expect(field()).toBeNull();
  });

  it('has no field for a new row and is read-only together with the form', () => {
    renderEditor(emptyRowDraft(1));
    expect(field()).toBeNull();
    cleanup();

    renderEditor(rowDraftOf(Calculated), vi.fn(), true);
    expect(field()?.disabled).toBe(true);
  });

  it('takes the target from the answer of the last save', () => {
    const saved = { ...Calculated, labelL10n: { values: { en: 'Total' } }, calculationTarget: 'Saved' } as unknown as RowDefDto;

    expect(rowDraftOf(Calculated, saved)).toMatchObject({ isCalculated: true, calculationTarget: 'Saved' });
  });

  it('sends the trimmed target, an empty one as "remove", and says nothing about a row that is not calculated', () => {
    const draft = rowDraftOf(Calculated);

    expect(rowBody({ ...draft, calculationTarget: ' Sum ' }).calculationTarget).toBe('Sum');
    expect(rowBody({ ...draft, calculationTarget: ' ' }).calculationTarget).toBe('');
    expect(rowBody(rowDraftOf({ ...Calculated, calculationRole: 'None' } as unknown as TemplateRowDto))).not.toHaveProperty('calculationTarget');
  });
});
