import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { ReportDatasetsPage } from '@/pages/admin/ReportDatasetsPage';
import { json } from '@/pages/admin/__tests__/externalCalculationsFixtures';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import type { ReportDatasetListItem } from '../api';

/** F336: the page of the report datasets says which of them read report views that are being rebuilt. Texts - from the seed. */
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function item(id: number, code: string, state: Partial<ReportDatasetListItem> = {}): ReportDatasetListItem {
  return {
    id,
    code,
    name: { en: code },
    consumer: null,
    hasDraft: false,
    isActive: true,
    publishedAt: null,
    publishedRevision: 1,
    templates: ['T'],
    ...state,
  };
}

const Me = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['ReportDataset.View'],
  simulatedForUserId: null,
  userId: 1,
  userName: 'tester',
};

async function show(items: ReportDatasetListItem[]): Promise<string[]> {
  const asked: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      asked.push(url);
      if (url.includes('/ui-strings/')) return Promise.resolve(json({ languageCode: 'en', revision: 1, strings: Catalog }));
      if (url.endsWith('/api/v1/me')) return Promise.resolve(json(Me));
      return Promise.resolve(json(url.includes('/api/v1/report-datasets') ? items : {}));
    }),
  );
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/report-datasets']}>
          <ReportDatasetsPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
  return asked;
}

const text = (mark: string): string => document.querySelector(`[${mark}]`)?.textContent ?? '';

describe('ViewsRebuildNotice', () => {
  it('names the datasets that wait and those whose rebuild did not finish, without a request of its own', async () => {
    const asked = await show([
      item(1, 'Fresh'),
      item(2, 'WaitsA', { viewsRebuildingSince: '2026-12-28T09:30:00Z' }),
      item(3, 'WaitsB', { viewsRebuildingSince: '2026-12-27T09:30:00Z' }),
      item(4, 'Broken', { viewsRebuildFailedAt: '2026-12-26T09:30:00Z' }),
    ]);

    await waitFor(() => expect(text('data-views-rebuilding')).toContain('WaitsA, WaitsB.'));
    expect(text('data-views-rebuilding')).toContain('Dec 27, 2026');
    expect(text('data-views-rebuild-failed')).toContain('in: Broken.');
    expect(text('data-views-rebuild-failed')).toContain('Dec 26, 2026');
    expect(asked.filter((url) => url.includes('/api/v1/report-datasets'))).toHaveLength(1);
  });

  it('shows the UTC moment of the server in the time of the reader', async () => {
    const shown = new Date(Date.UTC(2026, 11, 28, 9, 30));
    const clock = `${String(shown.getHours()).padStart(2, '0')}:${String(shown.getMinutes()).padStart(2, '0')}`;
    await show([item(1, 'Waits', { viewsRebuildingSince: '2026-12-28T09:30:00Z' })]);

    await waitFor(() => expect(text('data-views-rebuilding')).toContain(`, ${clock}.`));
  });

  it('says nothing when all views are current', async () => {
    await show([item(1, 'Fresh')]);

    expect((await screen.findAllByText('Fresh')).length).toBeGreaterThan(0);
    expect(text('data-views-rebuilding') + text('data-views-rebuild-failed')).toBe('');
  });
});
