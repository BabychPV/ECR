import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { CreateDatasetModal } from '@/features/reportDatasets/CreateDatasetModal';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import { json } from './externalCalculationsFixtures';

/**
 * ✎ integ-calc-pi-4: посилання «Рядки у Звітних наборах» з «Зовнішніх розрахунків» відкриває «Створити набір» з потоком
 * розрахунку як джерелом. Дані вигадані.
 *
 * ⛔ Доказ: у `CreateDatasetModal` прибрати `initialCalcSubject` з початкового `pick` — «потік обрано наперед» червоний.
 */
configure({ asyncUtilTimeout: 10_000 });

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('integ-calc-pi-4: «Створити набір» з потоком розрахунку', () => {
  it('потік, переданий посиланням, уже вибраний джерелом', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
        if (url.endsWith('/api/v1/report-datasets/calc-subjects')) {
          return json([
            {
              code: 'TEST_STREAM_A',
              isActive: true,
              methodologyCode: 'TEST_METHOD',
              methodologyId: 3,
              name: 'Test stream A',
              permitTypeCode: null,
            },
          ]);
        }
        return json([]);
      }),
    );
    await loadCatalog('en', 'private');
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter>
            <CreateDatasetModal opened onClose={() => undefined} onCreated={() => undefined} initialCalcSubject="TEST_STREAM_A" />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );
    const select = (await screen.findByLabelText(Catalog['reportDatasets.pick.calcSubject']!, { exact: false })) as HTMLInputElement;
    await waitFor(() => expect(select.value).toContain('TEST_STREAM_A'));
  });
});
