import type { JSX, ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TemplateColumnDto } from '@/api/types';
import { columnBody, columnDraftOf, emptyColumnDraft, type ColumnDefDto } from '../column';
import { ColumnEditor } from '../ColumnEditor';
import { PresentationEditor } from '../PresentationEditor';
import { ColumnsTable } from '../ctor/ColumnsTable';
import type { TemplateTable } from '../ctor/ctorModel';

/** F193: the switch «Show total» in the form of a column, in the appearance of a published version and for several columns at once. */

const full = {
  id: 5, code: 'DENS', headerL10n: { values: { en: 'Density' } }, ordinal: 1, dataType: 'Decimal', isRequired: false, isReadOnly: false,
  isHidden: false, precision: null, scale: null, defaultValue: null, displayFormat: null, styleId: null, lookupRegistryDefId: null,
  lookupFilter: null, unitId: null, widthPx: null,
} as ColumnDefDto;

function column(id: number, code: string, showTotal?: boolean, dataType = 'Decimal'): TemplateColumnDto {
  return {
    id, code, dataType, headerL10n: { values: { en: code } }, ordinal: id, isRequired: false, isHidden: false, isReadOnly: false,
    unitSymbol: null, formulaExpression: null, formulaDialect: null, displayFormat: null, headerGroupId: null, widthPx: null,
    ...(showTotal === undefined ? {} : { showTotal }),
  } as unknown as TemplateColumnDto;
}

function patches(): unknown[] {
  const bodies: unknown[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn((url: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') bodies.push(JSON.parse(String(init.body)) as unknown);
      const answer = url.endsWith('/api/v1/languages') ? [{ code: 'en', nameNative: 'English', isDefault: true }] : { presentationRevision: 3 };

      return Promise.resolve(new Response(JSON.stringify(answer), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    }),
  );

  return bodies;
}

function inPage(children: ReactNode): void {
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>{children}</QueryClientProvider>
    </MantineProvider>,
  );
}

const table = (columns: readonly TemplateColumnDto[]): JSX.Element => (
  <ColumnsTable
    table={{ id: 41, code: 'T', nameL10n: { values: { en: 'T' } }, ordinal: 1, rowMode: 'Fixed', maxDynamicRows: null, rows: [], headerGroups: [], columns } as unknown as TemplateTable}
    templateVersionId={9}
    presentationRevision={4}
    canEditPresentation
    canEditStructure={false}
    reorderPending={false}
    deletingCode={null}
    onReorder={vi.fn()}
    onUsage={vi.fn()}
    onPresentation={vi.fn()}
    onEdit={vi.fn()}
    onDelete={vi.fn()}
    onFormula={vi.fn()}
  />
);

const form = (dataType: string): JSX.Element => (
  <ColumnEditor
    draft={{ ...columnDraftOf(full), dataType: dataType as 'Decimal' }}
    disabled={false}
    saving={false}
    templateVersionId={9}
    onChange={vi.fn()}
    onSubmit={vi.fn()}
    onCancel={vi.fn()}
  />
);

const switchName = /columns\.showTotal⟧/;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('F193: the form of a column', () => {
  it('carries the setting from the server and back; a new column and an older answer show the total', () => {
    const off = columnDraftOf({ ...full, showTotal: false } as ColumnDefDto);

    expect(columnBody(off)).toHaveProperty('showTotal', false);
    expect(columnBody(columnDraftOf(full))).toHaveProperty('showTotal', true);
    expect(columnBody(emptyColumnDraft(0))).toHaveProperty('showTotal', true);
  });

  it.each(['Decimal', 'Int', 'Formula', 'Calculated'])('offers the switch for %s', (dataType) => {
    patches();
    inPage(form(dataType));

    expect(screen.getByRole('switch', { name: switchName })).toHaveProperty('checked', true);
  });

  it.each(['String', 'Date', 'Lookup', 'Bool'])('does not offer it for %s: such a column has no total', (dataType) => {
    patches();
    inPage(form(dataType));

    expect(screen.queryByRole('switch', { name: switchName })).toBeNull();
  });
});

describe('F193: a published version', () => {
  it('the switch sends one change of the appearance', async () => {
    const bodies = patches();
    inPage(<PresentationEditor templateVersionId={1} column={column(42, 'DENS')} onClose={() => undefined} />);

    const control = await screen.findByRole('switch', { name: switchName });
    expect(control).toHaveProperty('checked', true);
    fireEvent.click(control);
    fireEvent.click(screen.getByRole('button', { name: /common\.save/ }));

    await vi.waitFor(() => {
      expect(bodies).toEqual([[{ entityType: 'ColumnDef', entityId: 42, field: 'ShowTotal', value: '0' }]]);
    });
  });

  it('the list of columns marks a column without a total, and only such a one', () => {
    patches();
    inPage(table([column(1, 'MASS'), column(2, 'DENS', false), column(3, 'NOTE', false, 'String')]));

    expect(screen.getAllByText('⟦columns.noTotal⟧')).toHaveLength(1);
    expect(screen.getByText('(DENS)').closest('tr')?.textContent).toContain('⟦columns.noTotal⟧');
  });

  it('«Edit selected…» switches several columns in one request and leaves out those without a total or already switched off', async () => {
    const bodies = patches();
    inPage(table([column(1, 'MASS'), column(2, 'DENS', false), column(3, 'TEMP'), column(4, 'NOTE', undefined, 'String')]));

    fireEvent.click(screen.getByRole('checkbox', { name: '⟦columns.selectAll⟧' }));
    fireEvent.click(screen.getByRole('button', { name: '⟦columns.editSelected⟧' }));
    const dialog = await screen.findByRole('dialog');
    const control = within(dialog).getByRole('checkbox', { name: switchName }) as HTMLInputElement;
    expect(control.dataset['indeterminate']).toBe('true');
    // From «different» the first click is «on», the second «off».
    fireEvent.click(control);
    fireEvent.click(control);
    const apply = within(dialog).getByRole('button', { name: '⟦columns.bulkApply⟧' });
    await waitFor(() => expect(apply).toHaveProperty('disabled', false));
    fireEvent.click(apply);

    await vi.waitFor(() => {
      expect(bodies).toEqual([[1, 3].map((entityId) => ({ entityType: 'ColumnDef', entityId, field: 'ShowTotal', value: '0' }))]);
    });
  });
});
