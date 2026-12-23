import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { beginSignOut, resetSignOutForTests } from '@/api/client';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * F6-02: a value typed in an OPEN editor (without Enter) lives only in its
 * field - it is not in the edit store, and `registerUnloadFlush` did not know about it.
 * Closing the tab or F5 lost it silently. Now the grid raises the browser's native question
 * when the editor is open and the person has entered something in it.
 *
 * ⚠ The RevoGrid stub draws an open editor with the same markup as
 * `revogr-edit` (`.edit-input-wrapper`).
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => (
    <div data-testid="revogrid-stub">
      <div className="edit-input-wrapper">
        <input data-testid="cell-editor" />
      </div>
    </div>
  ),
}));

function column(): ColumnDto {
  return {
    code: 'C1',
    dataType: 'Int',
    defaultValue: null,
    displayFormat: null,
    header: 'C1',
    id: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal: 0,
    unitId: null,
    unitSymbol: null,
  };
}

function slice(value: number, version: string): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column()],
    rows: [
      {
        cells: { C1: value },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowVersion: version,
        rowKind: 'Item' as const,
      },
    ],
  };
}

function show(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(() =>
      Promise.resolve(new Response(JSON.stringify(slice(1, 'v1')), { status: 200, headers: { 'Content-Type': 'application/json' } })),
    ),
  );

  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={202609}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function unload(): boolean {
  const event = new Event('beforeunload', { cancelable: true });
  window.dispatchEvent(event);

  return event.defaultPrevented;
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  resetSignOutForTests();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: набране у відкритому редакторі при закритті вкладки (F6-02)', () => {
  it('у редакторі введено значення — браузер питає', async () => {
    show();
    const editor = await screen.findByTestId('cell-editor');
    fireEvent.focusIn(editor);
    fireEvent.input(editor, { target: { value: '125' } });

    // ⛔ Mutation: remove the `beforeunload` listener in `gridContainerRef` - false here.
    expect(unload()).toBe(true);
  });

  it('keys still wait for the field to open: the browser asks as well', async () => {
    show();
    const stub = await screen.findByTestId('revogrid-stub');
    stub.querySelector('.edit-input-wrapper')?.remove();
    expect(unload()).toBe(false);
    fireEvent.keyDown(stub, { key: 'Enter' }); // the window opens, the field is still to come
    fireEvent.keyDown(stub, { key: '5' });

    expect(unload()).toBe(true);
  });

  it('редактор відкрито без введення — без питання', async () => {
    show();
    fireEvent.focusIn(await screen.findByTestId('cell-editor'));

    expect(unload()).toBe(false);
  });

  it('сеанс уже закрито (вихід) — без питання: зберегти нема чим', async () => {
    show();
    const editor = await screen.findByTestId('cell-editor');
    fireEvent.focusIn(editor);
    fireEvent.input(editor, { target: { value: '125' } });
    beginSignOut();

    expect(unload()).toBe(false);
  });
});
