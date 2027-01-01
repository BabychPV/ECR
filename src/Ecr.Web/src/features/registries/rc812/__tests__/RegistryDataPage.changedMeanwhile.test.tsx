import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { loadCatalog } from '@/shared/i18n';
import type { RegistryBatchResult, RegistryRow } from '@/features/registries/rows/api';
import { mockServer, passed, showDataPage, storedRows, type SentBatch } from './fixtures';

vi.mock('@/features/registries/systemRegistryCodes', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/registries/systemRegistryCodes')>()),
  useSystemRegistryCodes: () => ({
    data: new Map([['gas.stream', 'STREAM'], ['gas.case', 'STREAM_CASE'], ['gas.composition', 'GAS_COMPOSITION']]),
    isSuccess: true,
    isPending: false,
    error: null,
    refetch: () => undefined,
  }),
}));

const cell = (r: number, c: number): HTMLElement => document.querySelector<HTMLElement>(`[data-cell="${String(r)}:${String(c)}"]`) as HTMLElement;

async function editText(r: number, c: number, text: string): Promise<void> {
  const target = cell(r, c);
  act(() => target.focus());
  fireEvent.keyDown(target, { key: 'Enter' });
  const input = await within(target).findByRole('textbox');
  fireEvent.change(input, { target: { value: text } });
  fireEvent.keyDown(input, { key: 'Enter' });
}

/** The server of two people: a row whose `baseVersion` is not the stored one is refused, as `RegistryBatchHandler` does. */
function server(stored: () => RegistryRow[]): SentBatch[] {
  const refuse = (sent: SentBatch): RegistryBatchResult => {
    const report = passed(sent);
    const rows = report.rows.map((row, index) => {
      const item = sent.items[index];
      const same = stored().some((r) => r.id === item?.id && r.version === item.baseVersion);
      return same ? row : { ...row, status: 'error' as never, errors: [{ field: null, errorCode: 'ECR-REG-4093', messageKey: 'err.ECR-REG-4093.entryChanged', params: {} }] as never };
    });
    return { ...report, rows, applied: !sent.dryRun && rows.every((row) => row.errors.length === 0) };
  };
  return mockServer({ rowsNow: stored, batch: refuse });
}

const withValues = (row: RegistryRow, version: string, values: Record<string, string>): RegistryRow => ({
  ...row,
  version,
  values: { ...row.values, ...Object.fromEntries(Object.entries(values).map(([f, value]) => [f, { value, display: null, unit: null }])) },
});

/** F445: somebody else has saved the entry that is edited here. */
describe('RegistryDataPage after somebody else has saved the same entry', () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it('loads what is stored now, keeps the typed value, names both, and the next save goes through', async () => {
    let rows = [...storedRows];
    const sent = server(() => rows);
    await loadCatalog('en', 'private');
    showDataPage();
    await screen.findByRole('grid');

    await editText(0, 2, '50');
    // Somebody else saves the same field and another one.
    rows = [withValues(storedRows[0] as RegistryRow, 'v2', { T_C: '47', CASE_NAME: '370 Spring' }), storedRows[1] as RegistryRow];

    const notice = await screen.findByTestId('registry-changed-meanwhile', {}, { timeout: 4000 });
    expect(notice.textContent).toContain('Somebody else has changed 1 entry that you are editing');
    fireEvent.click(within(notice).getByRole('button', { name: 'Load the new values' }));

    const loaded = await screen.findByTestId('registry-changed-loaded');
    expect(loaded.textContent).toContain('1D-2 · 370 Winter, Temperature: now 47, yours 50');
    expect(loaded.textContent).not.toContain('Case name');
    expect(cell(0, 2).textContent).toContain('50');
    await waitFor(() => expect(cell(0, 1).textContent).toContain('370 Spring'));

    fireEvent.keyDown(window, { key: 's', ctrlKey: true });
    await waitFor(() => expect(sent.filter((b) => !b.dryRun)).toHaveLength(1));
    expect(sent.find((b) => !b.dryRun)?.items[0]).toMatchObject({ id: 4411, baseVersion: 'v2', values: { T_C: '50' } });
    expect(await screen.findByText(/^Saved /)).toBeDefined();
  });

  it('says that nobody changed the same field, and drops the change of a deleted entry by name', async () => {
    let rows = [...storedRows];
    server(() => rows);
    await loadCatalog('en', 'private');
    showDataPage();
    await screen.findByRole('grid');

    await editText(0, 2, '50');
    rows = [withValues(storedRows[0] as RegistryRow, 'v2', { CASE_NAME: '370 Spring' }), storedRows[1] as RegistryRow];
    fireEvent.click(await screen.findByRole('button', { name: 'Load the new values' }, { timeout: 4000 }));
    expect((await screen.findByTestId('registry-changed-loaded')).textContent).toContain('Nobody else changed the same fields');

    rows = [storedRows[1] as RegistryRow];
    await editText(0, 2, '51');
    fireEvent.click(await screen.findByRole('button', { name: 'Load the new values' }, { timeout: 4000 }));
    await waitFor(() => expect(screen.getByTestId('registry-changed-loaded').textContent).toContain('deleted, your change of it is dropped'));
    expect(screen.queryByText(/unsaved change/)).toBeNull();
  });
});
