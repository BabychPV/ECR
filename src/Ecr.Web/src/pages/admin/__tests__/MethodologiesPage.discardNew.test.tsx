import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MethodologiesPage } from '@/pages/admin/MethodologiesPage';
import { testTheme } from '@/test/render';

/**
 * fx-live-fails-1210 (live 10.12): Esc in the «New methodology» dialog with a typed code asks «Discard changes?»
 * (shared shell `ResizableModal guard`); with nothing entered it closes immediately; «Cancel» — without a question.
 */
const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith('/api/v1/me')) {
        return json({
          denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false,
          permissions: ['Calculation.View', 'Calculation.EditFormula'], simulatedForUserId: null, userId: 1, userName: 'tester',
        });
      }
      if (url.includes('/api/v1/methodologies')) return json([]);

      return json(null);
    }),
  );
}

async function openNew(): Promise<void> {
  mockFetch();
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MethodologiesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
  const open = (await screen.findAllByRole('button', { name: '⟦methodologies.newMethodology⟧' }))[0];
  if (open === undefined) throw new Error('no New methodology button');
  fireEvent.click(open);
  await screen.findByRole('dialog');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologiesPage «New methodology»: Discard (fx-live-fails-1210)', () => {
  it('Esc з набраним кодом питає; Discard закриває', async () => {
    await openNew();
    fireEvent.change(screen.getByLabelText('⟦methodologies.code⟧'), { target: { value: 'X1' } });

    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });

    expect(await screen.findByTestId('dialog-discard')).toBeTruthy();
    expect(screen.getByRole('dialog')).toBeTruthy();

    fireEvent.click(screen.getByTestId('dialog-discard-confirm'));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('Esc без введеного закриває одразу', async () => {
    await openNew();

    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });
});
