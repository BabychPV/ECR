import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { Notifications, notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ImportPreview, ImportSplitCell } from '@/api/types';
import { cellSplitRequest, closeCellSplit } from '@/features/permits/history/splitRequest';
import { testTheme } from '@/test/render';
import { ImportPanel } from '../ImportPanel';

/**
 * fx-import-split-month: a workbook over values divided between permits. The preview says how many cells will not be written and
 * lists them with their parts; the message after the import repeats them, each with the split window.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, values?: Record<string, unknown>) => (values?.count === undefined ? key : `${key}:${String(values.count)}`),
}));

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

const parts = [
  { partNo: 1, permit: 'P-1', dayFrom: '2026-01-01', dayTo: '2026-01-14', value: '5.5' },
  { partNo: 2, permit: 'P-2', dayFrom: '2026-01-15', dayTo: '2026-01-31', value: null },
];
const cell = (columnCode: string, canReplace: boolean): ImportSplitCell => ({
  rowKey: 'R1', columnCode, oldValue: '12', newValue: canReplace ? null : '40', canReplace, parts,
  tableCode: 'T1', tableNameL10n: null, sheetNameL10n: null, tableInstanceId: 41, tableDefId: 701, sheetCopyId: null, partsHidden: false, excelCell: null,
});
const preview = (splitCells: ImportSplitCell[], changes = 1): ImportPreview => ({
  previewToken: 'tok',
  changes: Array.from({ length: changes }, (_, i) => ({
    rowKey: `R${String(i)}`, columnCode: 'X', oldValue: '1', newValue: '2', tableCode: 'T1', tableNameL10n: null, roundedFrom: null,
    replacesFormula: false, sheetNameL10n: null, tableInstanceId: 41,
  })),
  rejected: [], conflicts: [], overwritable: [], warnings: null, splitCells,
});

async function open(body: ImportPreview, answer: () => Response = () => json({ appliedCells: 1, rowVersions: {}, validation: [], recalculationJobId: null })): Promise<unknown[]> {
  const applied: unknown[] = [];
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.includes('/import/preview')) return json(body);
    if (url.includes('/import/apply')) {
      applied.push(JSON.parse(String(init?.body)));
      return answer();
    }
    if (url.includes('/jobs/')) return json({ state: 'Succeeded' });
    return json([]);
  }));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const { container } = render(
    <MantineProvider theme={testTheme}>
      <Notifications />
      <QueryClientProvider client={client}>
        <ImportPanel documentId={7} periodKey={202601} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await userEvent.upload(container.querySelector<HTMLInputElement>('input[type="file"]')!, new File(['x'], 'book.xlsx'));
  await screen.findByRole('dialog');

  return applied;
}

const apply = async (): Promise<void> => userEvent.click(screen.getByRole('button', { name: 'import.apply' }));

describe('ImportPanel: cells divided between permits', () => {
  beforeEach(() => {
    notifications.clean();
    closeCellSplit();
  });
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it('says before the apply how many cells will not be written, with their parts, and repeats them after it', async () => {
    const applied = await open(preview([cell('A', true), cell('B', false)]));

    const block = screen.getByTestId('import-split-cells');
    expect(block.textContent).toContain('import.splitTitle:2');
    expect(block.textContent).toMatch(/P-1 · .*: 5\.5/);
    expect(block.textContent).toContain('import.splitNoValue');
    expect(within(block).getAllByRole('checkbox')).toHaveLength(1);

    await apply();

    const left = await screen.findByTestId('import-split-left');
    expect(screen.getByText('import.splitLeftTitle:2')).toBeTruthy();
    expect(screen.queryByText('import.applied')).toBeNull();
    expect(applied).toEqual([{ previewToken: 'tok' }]);

    await userEvent.click(within(left).getByRole('button', { name: /B · R1/ }));
    expect(cellSplitRequest()).toMatchObject({ documentId: 7, periodKey: 202601, tableInstanceId: 41, tableDefId: 701, rowKey: 'R1', columnCode: 'B' });
    expect(screen.getByTestId('import-split-left')).toBeTruthy();
  });

  it('a marked cell goes to the server by its column and is no longer counted', async () => {
    const applied = await open(preview([cell('A', true)], 0));
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'import.apply' }).disabled).toBe(true);

    await userEvent.click(screen.getByRole('checkbox'));
    expect(screen.getByTestId('import-split-cells').textContent).toContain('import.splitTitle:0');
    await apply();

    await screen.findByText('import.applied');
    expect(applied).toEqual([
      { previewToken: 'tok', overwriteRows: [{ tableCode: 'T1', rowKey: 'R1', tableInstanceId: 41, columnCode: 'A' }] },
    ]);
    expect(screen.queryByTestId('import-split-left')).toBeNull();
  });

  it('nothing else to write: the split window opens from the preview', async () => {
    await open(preview([cell('B', false)], 0));

    await userEvent.click(screen.getByRole('button', { name: /import\.splitOpen/ }));

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(cellSplitRequest()).toMatchObject({ rowKey: 'R1', columnCode: 'B' });
  });

  it('who may not see the permits is told whom to ask and gets neither the mark nor the split window', async () => {
    await open(preview([{ ...cell('A', false), parts: [], partsHidden: true, excelCell: 'C12' }]));

    const block = screen.getByTestId('import-split-cells');
    expect(block.textContent).toContain('A · import.excelCell C12');
    expect(block.textContent).toContain('import.splitHidden');
    expect(within(block).queryByRole('checkbox')).toBeNull();
    expect(within(block).queryByRole('button')).toBeNull();
    await apply();

    const left = await screen.findByTestId('import-split-left');
    expect(left.textContent).toContain('import.splitHidden');
    expect(within(left).queryByRole('button')).toBeNull();
  });

  it('a background import names them when it has finished', async () => {
    await open(preview([cell('B', false)]), () => json({ jobId: 'job-1' }, 202));
    await apply();

    expect(await screen.findByText('import.splitLeftTitle:1')).toBeTruthy();
  });

  it('a refused import says nothing was left out: nothing was written at all', async () => {
    await open(preview([cell('B', false)]), () => json({ title: 'Conflict', status: 409, errorCode: 'ECR-CELL-0409', correlationId: 'c' }, 409));
    await apply();

    await waitFor(() => expect(screen.getAllByRole('alert').length).toBeGreaterThan(0));
    expect(screen.queryByTestId('import-split-left')).toBeNull();
    expect(screen.getByTestId('import-split-cells')).toBeTruthy();
  });
});
