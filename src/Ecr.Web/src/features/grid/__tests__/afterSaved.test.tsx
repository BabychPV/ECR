import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { inFlightRowKeys } from '../inFlightEdits';
import { hasFailedSave, pendingCount, pendingRejections, pendingSlice, resetPending } from '../pendingStore';
import { useDeleteRow } from '../useDeleteRow';
import { DocumentGrid } from '../DocumentGrid';
// The grid loads it when it mounts; here it must be ready at the first paste.
import '../pastePlan';

/**
 * F58 (a tester, 3 of 3): the server answered 200, a step after it threw, and the person read "The server rejected this change";
 * "Retry save" then met the person's own version. Only the request decides whether a change is saved.
 *
 * ⚠ The "server" keeps the value and the version and refuses a save made with another version, as the real one does.
 */
const refresh = vi.hoisted(() => ({ fails: true }));
const refusal = vi.hoisted(() => vi.fn());

vi.mock('@/features/grid/requiredInputsServer', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../requiredInputsServer')>()),
  refreshRequiredInputsAfterSave: (): void => {
    if (refresh.fails) throw new TypeError('refresh failed');
  },
}));

vi.mock('@/features/grid/refreshAfterDataChange', () => ({
  refreshAfterDataChange: (): never => {
    throw new TypeError('refresh failed');
  },
}));

vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<object>()), showApiError: refusal }));

// Ctrl+S sets the order.
vi.mock('@/features/grid/autosave', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/grid/autosave')>()),
  scheduleAutosave: (): void => undefined,
}));

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void }) => (
    <div data-testid="revogrid-stub">
      <div className="edit-input-wrapper">
        <input data-testid="editor-input" />
      </div>
      {['5', '7', ''].map((val) => (
        <button key={val} type="button" onClick={() => props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r1' }, val } })}>
          {`type-${val === '' ? 'nothing' : val}`}
        </button>
      ))}
    </div>
  ),
}));

const column = (code: string): ColumnDto =>
  ({
    code, dataType: 'Decimal', defaultValue: null, displayFormat: null, header: code, id: 1, isReadOnly: false, isRequired: false,
    isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 0, unitId: null, unitSymbol: null,
  }) as ColumnDto;

let stored: unknown = '1';
let version = 1;
let refuseNext = false;
const answers: number[] = [];

const slice = (): TableSliceDto => ({
  cellConfirmations: {},
  cellPermissions: {},
  periodKey: 202609,
  tableInstanceId: 1,
  columns: [column('C1')],
  rows: [{ cells: { C1: stored }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowVersion: `v${String(version)}`, rowKind: 'Item' }],
});

beforeEach(() => {
  stored = '1';
  version = 1;
  refuseNext = false;
  refresh.fails = true;
  answers.length = 0;
  refusal.mockClear();
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
      if (init?.method === 'DELETE') return json({ recalculationJobId: null });
      if (init?.method !== 'PATCH') return json(slice());

      const [row] = (JSON.parse(String(init.body)) as { rows: { baseVersion: string; cells: { value: unknown }[] }[] }).rows;
      const status = refuseNext ? 422 : row?.baseVersion === `v${String(version)}` ? 200 : 409;
      refuseNext = false;
      answers.push(status);
      if (status === 422) return json({ title: 'c', status, errorCode: 'ECR-CELL-0422', correlationId: 'c', columnCode: 'C1' }, status);
      if (status === 409) return json({ title: 'c', status, errorCode: 'ECR-CELL-0409', correlationId: 'c' }, status);

      stored = row?.cells[0]?.value;
      version += 1;
      return json({ appliedCells: 1, rowVersions: { r1: `v${String(version)}` }, validation: [] });
    }),
  );
});

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

async function show(): Promise<void> {
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202609} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('revogrid-stub');
}

function type(val: string): void {
  fireEvent.input(screen.getByTestId('editor-input'), { target: { value: val } });
  fireEvent.click(screen.getByRole('button', { name: `type-${val === '' ? 'nothing' : val}` }));
}

async function save(count: number): Promise<void> {
  await act(async () => {
    fireEvent.keyDown(screen.getByTestId('revogrid-stub'), { key: 's', ctrlKey: true });
    await Promise.resolve();
  });
  await answered(count);
}

async function answered(count: number): Promise<void> {
  await waitFor(() => expect(answers).toHaveLength(count));
  await waitFor(() => expect(inFlightRowKeys(1, 202609).size).toBe(0));
}

/** Nothing is left unsaved, nothing says "refused", the error is in the log, and the table was read again. */
async function shownAsSaved(): Promise<void> {
  expect(pendingCount()).toBe(0);
  expect(hasFailedSave(1, 202609)).toBe(false);
  expect(document.body.textContent).not.toMatch(/state\.errorTitle|request failed/i);
  expect(console.error).toHaveBeenCalledWith(expect.stringContaining('saved'), expect.any(TypeError));
  await waitFor(() => expect(vi.mocked(fetch).mock.calls.filter(([, init]) => init?.method === undefined).length).toBeGreaterThan(1));
}

describe('F58: an error after the answer of the server does not turn a saved change into a refused one', () => {
  it('one cell, and the next value of the same cell goes with the new row version', async () => {
    await show();
    type('5');
    await save(1);
    await shownAsSaved();
    expect(Number(stored)).toBe(5);

    type('7');
    await save(2);
    expect(answers).toEqual([200, 200]);
    expect(Number(stored)).toBe(7);
  });

  it('a paste', async () => {
    await show();
    fireEvent.paste(screen.getByTestId('revogrid-stub'), { clipboardData: { getData: () => '5' } });
    await answered(1);
    await shownAsSaved();
    expect(Number(stored)).toBe(5);
  });

  it('a cleared cell', async () => {
    await show();
    type('');
    await save(1);
    await shownAsSaved();
    expect(stored).toBeNull();
  });

  it('a deleted row: the table still hears that it is gone, and no refusal is shown', async () => {
    const onDeleted = vi.fn();
    const client = new QueryClient();
    const { result } = renderHook(() => useDeleteRow(1, 1, 202609, onDeleted), {
      wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
    });
    act(() => result.current.mutate({ rowKey: 'r1' }));

    await waitFor(() => expect(result.current.isSuccess).toBe(true));
    expect(onDeleted).toHaveBeenCalledTimes(1);
    expect(refusal).not.toHaveBeenCalled();
  });
});

describe('F58: a second value after a TRUE refusal', () => {
  it('is kept, sent with the version of the server, and saved', async () => {
    refresh.fails = false;
    await show();
    refuseNext = true;
    type('5');
    await save(1);
    expect(answers).toEqual([422]);
    expect(pendingRejections(1, 202609).size).toBe(1);

    type('7');
    expect([...pendingSlice(1, 202609).values()].map((edit) => Number(edit.value))).toEqual([7]);
    expect(pendingRejections(1, 202609).size).toBe(0);
    await save(2);

    expect(answers).toEqual([422, 200]);
    expect(Number(stored)).toBe(7);
    expect(pendingCount()).toBe(0);
  });
});
