import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, renderHook, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import type { ReportDatasetEditor } from '../api';
import { CheckResult } from '../CheckResult';
import { specFromTable, updateSource, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';
import { SourcesPanel } from '../SourcesPanel';
import { useDatasetEditor, type DatasetCheckState } from '../useDatasetEditor';

/**
 * integ-rds-ux: the check result (a stale one is not read as «can publish»), the new source dialog (what is still needed),
 * editing a source label makes the draft «changed». The texts are real, from the seeds.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(() => Promise.resolve({ items: [] })),
}));

afterEach(cleanup);

const schema: DatasetSourceSchema = {
  viewName: 'tbl_T',
  exists: true,
  columns: [{ name: 'A', kind: 'Text', typeName: 'nvarchar', isService: false, isCompanion: false }],
};
const ref = { templateCode: 'T', sheetCode: 'S', tableCode: 'W', shape: 'Wide' as const };
const base = specFromTable('Ds', { en: 'Ds' }, null, ref, schema);

const failing: DatasetCheckState = {
  canPublish: false,
  stale: false,
  diagnostics: [
    { level: 'Error', messageKey: 'rds.check.noSources', message: 'x', messageParams: null, sourceOrdinal: 1, columnCode: 'A' },
    { level: 'Warning', messageKey: 'rds.check.noSources', message: 'y', messageParams: null, sourceOrdinal: null, columnCode: null },
  ],
};

describe('CheckResult', () => {
  it('показує вердикт, підсумок і веде до першої помилки', async () => {
    const user = userEvent.setup();
    const goTo = vi.fn();
    render(
      <TestProviders>
        <CheckResult checked={failing} onGoTo={goTo} />
      </TestProviders>,
    );

    expect(screen.getByText('Cannot be published')).toBeTruthy();
    expect(document.querySelector('[data-check-summary]')?.textContent).toBe('Errors: 1, warnings and notes: 1');
    await user.click(screen.getByRole('button', { name: 'Show first error' }));
    expect(goTo).toHaveBeenCalledWith({ column: 'A', source: 1 });
  });

  it('застаріла перевірка не каже «можна публікувати» й не веде до клітинки', () => {
    render(
      <TestProviders>
        <CheckResult checked={{ canPublish: true, stale: true, diagnostics: [] }} onGoTo={vi.fn()} />
      </TestProviders>,
    );

    expect(screen.queryByText('Can be published')).toBeNull();
    expect(screen.getByText('Outdated: check again')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Show first error' })).toBeNull();
  });

  it('застарілі зауваження не ведуть до клітинки, якої вже може не бути', () => {
    render(
      <TestProviders>
        <CheckResult checked={{ ...failing, stale: true }} onGoTo={vi.fn()} />
      </TestProviders>,
    );

    expect(screen.queryByRole('button', { name: 'Show first error' })).toBeNull();
    expect(screen.queryByText('Cannot be published')).toBeNull();
  });

  it('чиста перевірка без правок — «можна публікувати»', () => {
    render(
      <TestProviders>
        <CheckResult checked={{ canPublish: true, stale: false, diagnostics: [] }} onGoTo={vi.fn()} />
      </TestProviders>,
    );

    expect(screen.getByText('Can be published')).toBeTruthy();
    expect(screen.queryByText('Outdated: check again')).toBeNull();
  });
});

function Panel({ initial }: { readonly initial: DatasetSpec }): JSX.Element {
  const [spec, setSpec] = useState(initial);
  return (
    <TestProviders>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <SourcesPanel datasetId={1} spec={spec} schemas={[undefined]} canCheckJoins={false} readOnly={false} onChange={setSpec} />
        <output data-testid="label">{spec.sources[0]?.label ?? ''}</output>
      </QueryClientProvider>
    </TestProviders>
  );
}

describe('нове джерело й підпис джерела', () => {
  it('«Ще потрібно» називає кожне невибране поле своїм підписом, а не «Template table»', async () => {
    const user = userEvent.setup();
    render(<Panel initial={base} />);

    await user.click(screen.getByRole('button', { name: 'Add source' }));
    await screen.findByRole('dialog');
    const needed = document.querySelector('[data-still-needed]')?.textContent ?? '';

    expect(needed).toContain('Template');
    expect(needed).toContain('Sheet');
    expect(needed).toContain('Table');
    expect(needed).not.toContain('Template table');
  });

  it('правка підпису джерела доходить до опису', async () => {
    const user = userEvent.setup();
    render(<Panel initial={base} />);

    await user.type(screen.getByRole('textbox', { name: /^Label/ }), 'sdfgdh');

    expect(screen.getByTestId('label').textContent).toBe('sdfgdh');
  });
});

describe('редактор набору: підпис джерела', () => {
  it('зміна підпису робить чернетку зміненою, а повернення старого — незміненою', () => {
    const initial = { datasetId: 1, isDraft: true, rowVersion: 'AA', spec: base } as unknown as ReportDatasetEditor;
    const client = new QueryClient();
    const { result } = renderHook(() => useDatasetEditor(initial), {
      wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
    });

    expect(result.current.dirty).toBe(false);
    act(() => result.current.change((current) => updateSource(current, 1, { label: 'New label' })));
    expect(result.current.dirty).toBe(true);
    expect(result.current.spec.sources[0]?.label).toBe('New label');
    act(() => result.current.change((current) => updateSource(current, 1, { label: null })));
    expect(result.current.dirty).toBe(false);
  });
});
