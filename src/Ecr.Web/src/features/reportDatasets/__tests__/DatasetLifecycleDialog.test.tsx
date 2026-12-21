import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import type { ReportDatasetListItem } from '../api';
import { DatasetLifecycleDialog } from '../DatasetLifecycleDialog';
import { filterDatasets, lifecycleAction } from '../listModel';

/** Dataset deletion and archive: the button leads to a dialog, the refusal «the view is read by other objects» names them and closes nothing. */
vi.mock('@/shared/i18n', async (importOriginal) => {
  const text = (key: string, params?: Record<string, string | number>): string =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    );
  return {
    ...(await importOriginal<typeof import('@/shared/i18n')>()),
    t: text,
    hasText: (key: string) => key in Catalog,
  };
});
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));

const fetchMock = vi.mocked(apiFetch);

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

function item(patch: Partial<ReportDatasetListItem>): ReportDatasetListItem {
  return {
    id: 7,
    code: 'Water',
    name: { en: 'Water' },
    consumer: null,
    isActive: true,
    publishedRevision: null,
    publishedAt: null,
    hasDraft: true,
    templates: ['Land'],
    ...patch,
  };
}

function open(dataset: ReportDatasetListItem, mode: 'delete' | 'archive', onClose = vi.fn()): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  render(
    <TestProviders>
      <QueryClientProvider client={client}>
        <DatasetLifecycleDialog dataset={dataset} mode={mode} onClose={onClose} />
      </QueryClientProvider>
    </TestProviders>,
  );
}

describe('lifecycleAction і перелік', () => {
  it('ніколи не публікований — видалити, опублікований — в архів, архівний — нічого; архівні ховає фільтр', () => {
    expect(lifecycleAction(item({}))).toBe('delete');
    expect(lifecycleAction(item({ publishedRevision: 2 }))).toBe('archive');
    expect(lifecycleAction(item({ isActive: false, publishedRevision: 2 }))).toBeNull();

    const rows = [item({ id: 1 }), item({ id: 2, isActive: false, publishedRevision: 1 })];
    expect(filterDatasets(rows, '', false).map((row) => row.id)).toEqual([1]);
    expect(filterDatasets(rows, '', true).map((row) => row.id)).toEqual([1, 2]);
  });
});

describe('DatasetLifecycleDialog', () => {
  it('видалення: DELETE без тіла, після успіху діалог закривається', async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();
    fetchMock.mockResolvedValue(undefined);
    open(item({}), 'delete', onClose);

    await user.click(screen.getByRole('button', { name: 'Delete dataset' }));

    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/report-datasets/7', { method: 'DELETE' });
  });

  it('архів вимагає причину; 409 «inUse» показує залежних і лишає діалог відкритим', async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();
    fetchMock.mockRejectedValue(
      new EcrApiError({
        status: 409,
        title: 'ECR-RDS-0409',
        errorCode: 'ECR-RDS-0409',
        extensions2: { dependants: ['dbo.Report_Water (VIEW)', 'dbo.usp_Water (SQL_STORED_PROCEDURE)'] },
      } as never),
    );
    open(item({ publishedRevision: 1 }), 'archive', onClose);

    const submit = screen.getByRole('button', { name: 'Archive dataset' });
    expect((submit as HTMLButtonElement).disabled).toBe(true);
    await user.type(screen.getByRole('textbox', { name: /Reason/ }), 'obsolete');
    await user.click(submit);

    expect(await screen.findByText('dbo.Report_Water (VIEW)')).toBeTruthy();
    expect(screen.getByText('dbo.usp_Water (SQL_STORED_PROCEDURE)')).toBeTruthy();
    expect(onClose).not.toHaveBeenCalled();
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/report-datasets/7/archive', {
      method: 'POST',
      body: JSON.stringify({ reason: 'obsolete' }),
    });
  });
});
