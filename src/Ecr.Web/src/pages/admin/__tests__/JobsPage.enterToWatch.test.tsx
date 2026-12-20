import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { JobsPage } from '@/pages/admin/JobsPage';

/**
 * The job id field did not react to Enter — only a click on «Watch».
 * The id most often arrives pasted from someone else's message
 * («look at why it failed»), and the natural next move is Enter, not reaching
 * for the mouse to the button.
 *
 * ⛔ Mutation proof: checks that Enter leads to the SAME
 * observable effect as a click on «Watch» — the id ends up in
 * the address (`?id=...`, `useUrlState`). Rolling back to a field without `onKeyDown` leaves
 * the address unchanged after Enter, and the test fails.
 */
function LocationProbe(): null {
  const location = useLocation();

  (globalThis as { __search?: string }).__search = location.search;

  return null;
}

function respond(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify(null), { status: 404 })),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={['/admin/jobs']}>
        <QueryClientProvider client={client}>
          <JobsPage />
          <LocationProbe />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  delete (globalThis as { __search?: string }).__search;
});

describe('JobsPage: Enter у полі ідентифікатора запускає ту саму дію, що й «Watch»', () => {
  it('Enter переносить ідентифікатор в адресу так само, як клік «Watch»', async () => {
    respond();
    const user = userEvent.setup();
    show();

    // ✎ UI-28: the id field is in the «Find a job by id» dialog from the header
    // (the mockup has no field above the list), the job opens in a drawer.
    await user.click(await screen.findByRole('button', { name: '⟦jobs.findById⟧' }));
    const input = await screen.findByLabelText('⟦jobs.id⟧');
    await user.type(input, 'job-abc-123{Enter}');

    await waitFor(() => expect((globalThis as { __search?: string }).__search).toBe('?panel=job-abc-123'));
    // The dialog closed — the id does not stay hanging over the drawer.
    await waitFor(() => expect(screen.queryByLabelText('⟦jobs.id⟧')).toBeNull());
  });
});
