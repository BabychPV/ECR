import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';
import { testTheme } from '@/test/render';

/**
 * The "Recalculate" nuance: the sheet's formulas read neighbouring sheets of the same
 * document (Q-331). It used to be explained by a Mantine `Tooltip` — it did not give
 * the button `aria-describedby`, so a reader announced only "Recalculate".
 *
 * ⛔ Mutation proof: bring back `Tooltip` instead of `Hint` in `SheetActions.tsx`
 * — both description assertions go red.
 */
const CurrentUser = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'tester',
};

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(JSON.stringify(CurrentUser), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions: підказка «Recalculate» доступна з клавіатури', () => {
  it('кнопка має опис без наведення, і фокус табуляцією показує підказку', async () => {
    mockFetch();
    const user = userEvent.setup();

    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <SheetActions documentId={1} sheetDefId={2} periodKey={202401} state="Draft" />
        </QueryClientProvider>
      </MantineProvider>,
    );

    const button = await screen.findByRole('button', {
      name: /recalculate/i,
      description: /workflow\.recalculateHint/,
    });

    // The button itself is in the tab order — `Hint` adds no extra `tabindex`.
    expect(button.hasAttribute('tabindex')).toBe(false);

    await user.tab();
    expect(document.activeElement).toBe(button);
    expect((await screen.findByRole('tooltip')).textContent).toMatch(/workflow\.recalculateHint/);
  });
});
