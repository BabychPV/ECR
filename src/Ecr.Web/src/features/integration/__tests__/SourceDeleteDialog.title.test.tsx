import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SourceDeleteDialog } from '../SourceDeleteDialog';

/** fx-delayed-job-overflow AC-5: the delete dialog title carries the source name at once (before and after the impact response). */
function show(name: string | undefined): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SourceDeleteDialog kind="DataSource" id={7} {...(name === undefined ? {} : { name })} opened onClose={() => {}} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function title(): string {
  return document.body.querySelector('[data-source-delete-dialog] .mantine-Modal-title')?.textContent ?? '';
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SourceDeleteDialog title', () => {
  it('до відповіді з наслідками заголовок уже містить назву з рядка', async () => {
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => {})));
    show('PI-OLD-CONN');

    await waitFor(() => expect(title()).not.toBe(''));
    expect(title()).toContain('sources.delete.title.DataSource');
    expect(title()).toContain('PI-OLD-CONN');
  });

  it('після відповіді заголовок містить назву з сервера', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        new Response(
          JSON.stringify({ name: 'SERVER-NAME', version: 'v1', impactHash: 'h', retentionDays: 30, blockers: [], running: [], counts: [], groups: [] }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        ),
      ),
    );
    show('ROW-NAME');

    await waitFor(() => expect(title()).toContain('SERVER-NAME'));
    expect(title()).not.toContain('ROW-NAME');
  });
});
