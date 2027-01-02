import { useState, type JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TestProviders } from '@/test/render';
import { catalogText } from '@/test/__tests__/a11yFixtures';
import { apiFetch } from '@/api/client';
import { AddSourceModal } from '../AddSourceModal';
import { baseMissing } from '../BaseSourceFields';
import { addColumn, emptySpec, newBaseSource, type DatasetSpec } from '../draftModel';
import { SourcesPanel } from '../SourcesPanel';
import { EmptySourcePick, pickSource } from '../SourceTablePicker';

/** F448: a source may start from a permit, its table or a registry, and its author answers for drafts and for rows not in force. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => catalogText(key, params),
}));

const exists = { value: true };
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn((url: string) =>
    Promise.resolve(
      url.includes('/join-columns') || url.includes('shape=GasComposition')
        ? {
            viewName: 'pt_TYPE_A_LIMITS',
            exists: exists.value,
            columns: [
              { name: 'volume', kind: 'Number', sqlType: 'decimal', isService: false, isCompanion: false },
              { name: '_EntryId', kind: 'Number', sqlType: 'int', isService: true, isCompanion: false },
            ],
          }
        : url.startsWith('/api/v1/registries') || url.endsWith('/calc-subjects')
          ? []
          : { items: [], total: 0 },
    ),
  ),
}));

beforeEach(() => {
  exists.value = true;
  vi.mocked(apiFetch).mockClear();
});
afterEach(cleanup);

function shown(node: JSX.Element): void {
  render(
    <TestProviders>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>{node}</QueryClientProvider>
    </TestProviders>,
  );
}

const dataset = (): DatasetSpec =>
  addColumn(addColumn(emptySpec('Ds', { en: 'Ds' }), { code: 'Volume', kind: 'Number' }), { code: 'Other', kind: 'Text' });

async function choose(user: ReturnType<typeof userEvent.setup>, field: string, option: string): Promise<void> {
  await user.click(screen.getByRole('textbox', { name: field }));
  await user.click(await screen.findByRole('option', { name: option }));
}

async function addTable(user: ReturnType<typeof userEvent.setup>): Promise<void> {
  await choose(user, 'Row shape', 'Table of a permit');
  await user.type(screen.getByRole('textbox', { name: 'Permit type code' }), 'TYPE_A');
  await user.type(screen.getByRole('textbox', { name: 'Table code' }), 'LIMITS');
  await choose(user, 'Drafts', 'Leave out');
  await choose(user, 'Not in force', 'Leave out');
}

describe('adding a source that starts from a table of a permit', () => {
  it('waits for the answers and takes the columns of the same name', async () => {
    const user = userEvent.setup();
    const onAdd = vi.fn<(next: DatasetSpec) => void>();
    shown(<AddSourceModal spec={dataset()} opened onClose={vi.fn()} onAdd={onAdd} />);

    await addTable(user);
    const add = screen.getByRole('button', { name: 'Add source' });
    expect((add as HTMLButtonElement).disabled).toBe(true); // it is not said on which day
    await choose(user, 'In force on', 'The day of the report (today)');
    await user.click(add);

    await waitFor(() => expect(onAdd).toHaveBeenCalledTimes(1));
    const source = onAdd.mock.lastCall?.[0].sources[0];
    expect(source).toMatchObject({
      shape: 'PermitTable', templateCode: '', fromYearMonth: null, succeeds: null,
      base: { permitType: 'TYPE_A', table: 'LIMITS', registry: null, drafts: 'LeaveOut', notInForce: 'LeaveOut', inForce: 'Today' },
      map: { Volume: { kind: 'Column', column: 'volume' } },
    });
    expect(source?.map).not.toHaveProperty('Other');
    const asked = vi.mocked(apiFetch).mock.calls.map(([url]) => url);
    expect(asked).toContain('/api/v1/report-datasets/join-columns?code=TYPE_A&kind=PermitTable&table=LIMITS');
    expect(asked.some((url) => url.includes('automap') || url.includes('source-columns'))).toBe(false);
  });

  it('says what to check when there is nothing to read, and adds nothing', async () => {
    exists.value = false;
    const user = userEvent.setup();
    const onAdd = vi.fn();
    shown(<AddSourceModal spec={dataset()} opened onClose={vi.fn()} onAdd={onAdd} />);

    await addTable(user);
    await choose(user, 'In force on', 'The day of the report (today)');
    await user.click(screen.getByRole('button', { name: 'Add source' }));

    expect(await screen.findByText(catalogText('reportDatasets.base.viewMissing'))).toBeTruthy();
    expect(onAdd).not.toHaveBeenCalled();
  });
});

describe('adding a source that starts from the gas composition', () => {
  it('asks what one row is and keeps the level, not a code of a registry', async () => {
    const user = userEvent.setup();
    const onAdd = vi.fn<(next: DatasetSpec) => void>();
    shown(<AddSourceModal spec={dataset()} opened onClose={vi.fn()} onAdd={onAdd} />);

    await choose(user, 'Row shape', 'Gas composition');
    await choose(user, 'Drafts', 'Leave out');
    await choose(user, 'Not in force', 'Show');
    const add = screen.getByRole('button', { name: 'Add source' });
    expect((add as HTMLButtonElement).disabled).toBe(true); // it is not said what one row is
    await choose(user, 'One row is', 'component');
    await user.click(add);

    await waitFor(() => expect(onAdd).toHaveBeenCalledTimes(1));
    expect(onAdd.mock.lastCall?.[0].sources[0]).toMatchObject({
      shape: 'GasComposition',
      base: { gasLevel: 'Component', permitType: null, table: null, registry: null, drafts: 'LeaveOut', notInForce: 'Show' },
      map: { Volume: { kind: 'Column', column: 'volume' } },
    });
    expect(vi.mocked(apiFetch).mock.calls.map(([url]) => url)).toContain('/api/v1/report-datasets/source-columns?shape=GasComposition&gasLevel=Component');
  });
});

describe('the answers of a source', () => {
  it.each([
    [{}, ['Registry code', 'Drafts', 'Not in force']],
    [{ registry: ' ', drafts: 'Show', notInForce: 'Show' } as const, ['Registry code']],
    [{ registry: 'R', drafts: 'Show', notInForce: 'Show' } as const, []],
    [{ registry: 'R', drafts: 'Show', notInForce: 'LeaveOut' } as const, ['In force on']],
    [{ registry: 'R', drafts: 'Show', notInForce: 'LeaveOut', inForce: 'Date' } as const, ['Date']],
    [{ registry: 'R', drafts: 'Show', notInForce: 'LeaveOut', inForce: 'Range', inForceFrom: '2026-02-01', inForceTo: '2026-01-31' } as const, ['Last day']],
    [{ registry: 'R', drafts: 'Show', notInForce: 'LeaveOut', inForce: 'Range', inForceFrom: '2026-02-01', inForceTo: '2026-02-01' } as const, []],
  ])('%j still needs %j', (base, needed) => {
    expect(baseMissing('Registry', base)).toEqual(needed);
    expect(pickSource({ ...EmptySourcePick, shape: 'Registry', base }) === null).toBe(needed.length > 0);
  });

  it('keeps only the codes of its own shape', () => {
    expect(newBaseSource('Registry', { registry: ' R ', permitType: 'TYPE_A', table: 'T' }).base).toMatchObject({ registry: 'R', permitType: null, table: null });
    expect(newBaseSource('Permit', { permitType: 'TYPE_A', table: 'T', registry: 'R' }).base).toMatchObject({ registry: null, permitType: 'TYPE_A', table: null });
  });

  it('are changed in the list of sources, where such a source has no months', async () => {
    const user = userEvent.setup();
    const source = newBaseSource('Registry', { registry: 'PLACES', drafts: 'LeaveOut', notInForce: 'LeaveOut', inForce: 'Today' });
    let current = { ...dataset(), sources: [source] };
    function Harness(): JSX.Element {
      const [spec, setSpec] = useState(current);
      current = spec;
      return <SourcesPanel datasetId={1} spec={spec} schemas={[]} canCheckJoins={false} readOnly={false} onChange={setSpec} />;
    }

    shown(<Harness />);
    expect(screen.getByText('No months: these rows belong to no document.')).toBeTruthy();
    expect(screen.queryByRole('textbox', { name: catalogText('reportDatasets.sources.fromOf', { n: 1 }) })).toBeNull();

    await user.click(screen.getByRole('button', { name: 'Rows taken' }));
    await screen.findByRole('dialog');
    await choose(user, 'Drafts', 'Show');
    await user.click(screen.getByRole('button', { name: 'Apply' }));

    await waitFor(() => expect(current.sources[0]?.base).toMatchObject({ registry: 'PLACES', drafts: 'Show', inForce: 'Today' }));
    expect(screen.queryByRole('dialog')).toBeNull();
  });
});
