import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import { GasCompositionPage } from '../GasCompositionPage';

const notify = vi.hoisted(() => ({ showDone: vi.fn(), showWarning: vi.fn(), showApiError: vi.fn() }));
vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<object>()), ...notify }));

/**
 * fx-admin-polish AC-5 (LOW): after deleting a stream the toast names WHAT was deleted ("Deleted: Units 331-332 flare."), not a bare
 * "Deleted.". Mutation: bring back `showDone(t('gasComposition.deleted'))` — red.
 */
configure({ asyncUtilTimeout: 10_000 });

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const Stream = {
  id: 11,
  streamId: 9130,
  number: '416',
  name: 'Units 331-332 flare',
  isOnshore: true,
  isSour: true,
  isHmb: true,
  hidden: false,
  caseCount: 0,
  versionCount: 0,
  latestFrom: null,
  deviatingVersions: 0,
  lowSumVersions: 0,
  noCompositionVersions: 0,
};

const Detail = { ...Stream, hmbDoc: null, group: 1, canEdit: true, cases: [] };

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.clearAllMocks();
});

describe('«Склад газу»: тост видалення називає потік', () => {
  it('«Deleted: <назва>»', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
        if (url.includes('/api/v1/me')) {
          return json({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: ['GasComposition.View', 'GasComposition.Edit'],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          });
        }
        if (url.endsWith('/api/v1/gas-composition/streams/11') && init?.method === 'DELETE') return json({ failedYears: [], queuedYears: [2026, 2027] });
        if (url.endsWith('/api/v1/gas-composition/streams')) {
          return json({ streams: [Stream], canEdit: true, canImport: false, import: { available: false, lastRun: null }, sumCheck: null });
        }
        if (url.endsWith('/api/v1/gas-composition/streams/11')) return json(Detail);
        if (url.endsWith('/api/v1/gas-composition/components')) return json([]);

        return json(null);
      }),
    );
    await loadCatalog('en', 'private');
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter initialEntries={['/admin/gas-composition']}>
            <GasCompositionPage />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: Stream.name }));
    fireEvent.click(await screen.findByRole('button', { name: Catalog['gasComposition.deleteStream']! }));
    // The confirmation is the last open modal (the stream drawer is under it).
    await waitFor(() => {
      expect(screen.getAllByRole('dialog').length).toBeGreaterThan(1);
    });
    const dialog = screen.getAllByRole('dialog').at(-1)!;
    fireEvent.click(within(dialog).getByRole('button', { name: Catalog['common.delete']! }));

    await waitFor(() => {
      expect(notify.showDone).toHaveBeenCalledTimes(1);
    });
    const toast = String(notify.showDone.mock.calls[0]?.[0]);
    expect(toast).toContain(Stream.name);

    // The deletion makes documents old too: which years are recalculated, and that approval waits for it.
    expect(toast).toContain(Catalog['gasComposition.recalcQueued']!.replace('{years}', '2026, 2027'));
    expect(toast).toContain('submitted and approved when the recalculation is done');
    expect(notify.showWarning).not.toHaveBeenCalled();
  });
});
