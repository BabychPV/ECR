import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PipelinePage } from '@/pages/admin/PipelinePage';
import { testTheme } from '@/test/render';

/**
 * fx-admin-polish AC-5 (LOW): "Pipeline" had no description — now there is one sentence under the heading saying what it is. Mutation: remove `meta` — red.
 */
afterEach(() => vi.unstubAllGlobals());

describe('PipelinePage: опис екрана', () => {
  it('під заголовком — опис', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } })),
    );
    render(
      <MantineProvider theme={testTheme}>
        <MemoryRouter>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <PipelinePage />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    expect(await screen.findByText('⟦pipeline.description⟧')).toBeTruthy();
  });
});
