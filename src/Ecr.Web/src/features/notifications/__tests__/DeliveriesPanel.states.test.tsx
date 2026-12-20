import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DeliveriesPanel } from '@/features/notifications/DeliveriesPanel';
import { testTheme } from '@/test/render';

/**
 * Delivery log: the "no permission" and "loading" states (`ФВ-14.22`).
 *
 * ⚠ 500 and an empty log are already guarded by `DeliveriesPanel.test.tsx`. Here — 403 and
 * a request in flight: "no notifications were sent" is a claim about the past, and neither a refusal of
 * the right nor an unfinished request should make it.
 */
configure({ asyncUtilTimeout: 10_000 });

function serve(answer: () => Promise<Response>): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (!url.includes('/api/v1/notifications/deliveries')) throw new Error(`Немає мока для ${url}`);

      return answer();
    }),
  );
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DeliveriesPanel />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function noEmptyTexts(): void {
  expect(screen.queryByText('⟦notifications.noDeliveries⟧')).toBeNull();
  expect(screen.queryByText('⟦notifications.noDeliveriesHint⟧')).toBeNull();
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('DeliveriesPanel — стани', () => {
  it('403: відмова з кодом, а не «сповіщень не було»', async () => {
    serve(() =>
      Promise.resolve(
        new Response(
          JSON.stringify({ title: 'Forbidden', status: 403, errorCode: 'ECR-AUTH-0403', correlationId: 'c', detail: null }),
          { status: 403, headers: { 'Content-Type': 'application/problem+json' } },
        ),
      ),
    );
    show();

    expect((await screen.findByRole('alert')).textContent).toContain('ECR-AUTH-0403');
    noEmptyTexts();
    expect(screen.queryByRole('table')).toBeNull();
  });

  it('у дорозі: «завантаження», а не «сповіщень не було»', async () => {
    serve(() => new Promise<Response>(() => undefined));
    show();

    expect((await screen.findByRole('status')).getAttribute('aria-busy')).toBe('true');
    noEmptyTexts();
    expect(screen.queryByRole('table')).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  });
});
