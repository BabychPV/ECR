import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { inFlightRowKeys } from '../inFlightEdits';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
// The grid loads it when it mounts; here it must be ready at the first paste.
import '../pastePlan';

/**
 * Every save says which value it replaces (`expected`), and a person's own quick edits never conflict with each other.
 *
 * ⚠ The "server" here applies the real rule: it keeps the value and refuses a save whose `expected` is another one. So a
 * wrong value is seen as a `409`, not as a wrong literal in a request. Autosave is muted: Ctrl+S sets the order.
 */
vi.mock('@/features/grid/autosave', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/grid/autosave')>();

  return { ...actual, scheduleAutosave: (): void => undefined };
});

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void }) => (
    <div data-testid="revogrid-stub">
      <div className="edit-input-wrapper">
        <input data-testid="editor-input" />
      </div>
      {['5', '0', '7'].map((val) => (
        <button
          key={val}
          type="button"
          onClick={() => props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r1' }, val } })}
        >
          {`type-${val}`}
        </button>
      ))}
    </div>
  ),
}));

function column(code: string): ColumnDto {
  return {
    code,
    dataType: 'Decimal',
    defaultValue: null,
    displayFormat: null,
    header: code,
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

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column('C1')],
    rows: [
      {
        cells: { C1: '0' },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowVersion: 'v1',
        rowKind: 'Item' as const,
      },
    ],
  };
}

/** The value the "server" keeps, and what it answered. */
let stored: unknown = '0';
const answers: number[] = [];
const waiting: (() => void)[] = [];

/** Holds the answers until they are released - a save "in flight". */
let hold = false;

function mockServer(): void {
  stored = '0';
  hold = false;
  answers.length = 0;
  waiting.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn((_path: string, init?: RequestInit) => {
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
      if (init?.method !== 'PATCH') return Promise.resolve(json(sliceFixture()));

      const [row] = (JSON.parse(String(init.body)) as { rows: { cells: { value: unknown; expected?: { value: unknown } }[] }[] }).rows;
      const cell = row?.cells[0];

      return new Promise<Response>((resolve) => {
        const answer = (): void => {
          const seen = cell?.expected;
          if (seen === undefined || Number(seen.value) !== Number(stored)) {
            answers.push(409);
            resolve(json({ title: 'c', status: 409, detail: 'c', errorCode: 'ECR-CELL-0409', correlationId: 'c' }, 409));

            return;
          }

          stored = cell?.value;
          answers.push(200);
          resolve(json({ appliedCells: 1, rowVersions: { r1: `v${String(answers.length + 1)}` }, validation: [] }));
        };

        if (hold) waiting.push(answer);
        else answer();
      });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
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

function type(val: string): void {
  fireEvent.input(screen.getByTestId('editor-input'), { target: { value: val } });
  fireEvent.click(screen.getByRole('button', { name: `type-${val}` }));
}

async function pressCtrlS(): Promise<void> {
  await act(async () => {
    fireEvent.keyDown(screen.getByTestId('revogrid-stub'), { key: 's', ctrlKey: true });
    await Promise.resolve();
  });
}

async function release(): Promise<void> {
  hold = false;
  await act(async () => {
    waiting.splice(0).forEach((answer) => answer());
    await Promise.resolve();
  });
  await waitFor(() => expect(inFlightRowKeys(1, 202609).size).toBe(0));
}

async function saved(count: number): Promise<void> {
  await waitFor(() => expect(answers).toHaveLength(count));
  await waitFor(() => expect(inFlightRowKeys(1, 202609).size).toBe(0));
}

function paste(text: string): void {
  fireEvent.paste(screen.getByTestId('revogrid-stub'), { clipboardData: { getData: () => text } });
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: the value a save replaces', () => {
  it('fast typing: the second value is based on the first one still in flight', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    hold = true;
    type('5');
    await pressCtrlS();
    type('7');
    await release();
    await pressCtrlS();
    await saved(2);

    expect(answers).toEqual([200, 200]);
    expect(Number(stored)).toBe(7);
  });

  it('paste, then an edit of the same cell while the paste is in flight', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    hold = true;
    paste('5');
    await waitFor(() => expect(waiting).toHaveLength(1));
    type('7');
    await release();
    await pressCtrlS();
    await saved(2);

    expect(answers).toEqual([200, 200]);
    expect(Number(stored)).toBe(7);
  });

  it('undo right after the save', async () => {
    mockServer();
    show();
    const grid = await screen.findByTestId('revogrid-stub');

    type('5');
    await pressCtrlS();
    await saved(1);
    fireEvent.keyDown(grid, { key: 'z', ctrlKey: true });
    await saved(2);

    expect(answers).toEqual([200, 200]);
    expect(Number(stored)).toBe(0);
  });

  it("somebody else's value is not overwritten", async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    stored = '50';
    type('5');
    await pressCtrlS();
    await saved(1);

    expect(answers).toEqual([409]);
    expect(stored).toBe('50');
  });
});
