import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { theme } from '@/shared/theme/theme';
import type { components } from '@/api/schema';
import { RowEditor } from '@/features/templates/RowEditor';
import { emptyRowDraft, rowBody, rowDraftOf } from '@/features/templates/row';

/** fx-month-rows-two-numbers: the month of a row decides what an approval protects, so a person must see it and be able to change it. */
type TemplateRowDto = components['schemas']['TemplateRowDto'];

afterEach(cleanup);

const March = { rowKey: 'B3', label: 'Block', ordinal: 3, rowKind: 'Group', parentRowKey: null, isReadOnly: false, monthNumber: 3 } as unknown as TemplateRowDto;

function renderEditor(hasRowMonths: boolean): void {
  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={new QueryClient()}>
        <RowEditor
          draft={rowDraftOf(March)}
          disabled={false}
          saving={false}
          onChange={vi.fn()}
          onSubmit={vi.fn()}
          onCancel={vi.fn()}
          hasRowMonths={hasRowMonths}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('RowEditor: month of the row', () => {
  it('is offered only in a table that is kept once for the year', () => {
    renderEditor(false);
    expect(screen.queryByRole('textbox', { name: /rows\.month/ })).toBeNull();
    cleanup();
    renderEditor(true);
    expect(screen.queryByRole('textbox', { name: /rows\.month/ })).not.toBeNull();
  });

  it('goes to the server as it is; an empty one as zero, which removes it', () => {
    expect(rowBody(rowDraftOf(March)).monthNumber).toBe(3);
    expect(rowBody({ ...rowDraftOf(March), monthNumber: null }).monthNumber).toBe(0);
    expect(rowBody(emptyRowDraft(1)).monthNumber).toBe(0);
  });
});
