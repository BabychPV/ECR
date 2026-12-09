import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid, forgetAsOfRequired } from '../DocumentGrid';

/**
 * perf-doc93: перелік цілей Lookup (`GET /api/v1/registries?includePermitHeaders=true`) запитується ОДРАЗУ, паралельно
 * зі зрізом, а не після нього (HSE401: перелік чекав 6 430-рядковий зріз і ще раз перебудовував сітку перед першою
 * коміркою). Мутація: прибрати попередній запит у `DocumentGrid` → поки зріз їде, переліку не питають → червоне.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

afterEach(() => {
  cleanup();
  forgetAsOfRequired();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: перелік цілей Lookup — паралельно зі зрізом', () => {
  it('питає перелік довідників, поки зріз ще не прийшов', async () => {
    const requested: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        requested.push(url);
        if (url.includes('/api/v1/registries?')) {
          return new Response(JSON.stringify([]), { status: 200, headers: { 'Content-Type': 'application/json' } });
        }

        // Зріз (і решта) не відповідає: перевірка — що перелік не чекає на нього.
        return await new Promise<Response>(() => undefined);
      }),
    );

    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <DocumentGrid
            documentId={1}
            tableInstanceId={1}
            tableDefId={1}
            periodKey={202609}
            periodEnd="2026-09-30"
            readOnly={false}
            allowsDynamicRows={false}
            maxDynamicRows={null}
          />
        </QueryClientProvider>
      </MantineProvider>,
    );

    await waitFor(() => expect(requested.some((u) => u.includes('/api/v1/registries?includePermitHeaders=true'))).toBe(true));
    expect(requested.some((u) => u.includes('/tables/1/compact'))).toBe(true);
  });
});
