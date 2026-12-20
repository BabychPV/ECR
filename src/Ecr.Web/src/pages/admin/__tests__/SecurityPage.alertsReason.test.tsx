import { describe, it, expect, afterEach, beforeAll, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { withTestDefaults } from '@/test/render';

/**
 * The alerts toggle of a user without an email is disabled (`D-125`). The reason
 * ("set the address first") was shown by a Mantine `Tooltip` â€” only under the mouse. But
 * a disabled `<input>` cannot be focused, so from the keyboard the reason was NEVER
 * visible, and the reader heard only "disabled".
 *
 * â›” Mutation proof: restore the `Tooltip` in `SecurityPage.tsx` â€” both the
 * description and the visible text go red.
 */
const Users = {
  items: [
    {
      id: 1,
      userName: 'with.mail',
      displayName: 'With Mail',
      provider: 'Windows',
      email: 'with@example.com',
      isActive: true,
      isBootstrapAdmin: false,
      isLockedOut: false,
      mustChangePassword: false,
      receivesAlerts: false,
    },
    {
      id: 2,
      userName: 'no.mail',
      displayName: 'No Mail',
      provider: 'Windows',
      email: null,
      isActive: true,
      isBootstrapAdmin: false,
      isLockedOut: false,
      mustChangePassword: false,
      receivesAlerts: false,
    },
  ],
  nextCursor: null,
  totalCount: 2,
};

function jsonResponse(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

function stubFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/roles')) return Promise.resolve(jsonResponse([]));
      if (url.includes('/users')) return Promise.resolve(jsonResponse(Users));

      if (url.includes('/me')) {
        return Promise.resolve(
          jsonResponse({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: ['Security.ManageUsers'],
            simulatedForUserId: null,
            userId: 9,
            userName: 'tester',
          }),
        );
      }

      return Promise.resolve(jsonResponse([]));
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/security?tab=users']}>
          <SecurityPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function alertsSwitchOf(userName: string): HTMLInputElement {
  return screen.getByLabelText(new RegExp(`security\\.alerts.*${userName}`)) as HTMLInputElement;
}

/** The text that the element's `aria-describedby` points to. */
function description(el: HTMLElement): string {
  return (el.getAttribute('aria-describedby') ?? '')
    .split(' ')
    .filter(Boolean)
    .map((id) => document.getElementById(id)?.textContent ?? '')
    .join(' ');
}

/** The element and all its ancestors are visible â€” not `hidden`, not `display:none`. */
function isShown(el: HTMLElement): boolean {
  for (let node: HTMLElement | null = el; node !== null; node = node.parentElement) {
    if (node.hidden || getComputedStyle(node).display === 'none') return false;
  }

  return true;
}

/**
 * âš  The users tab mounts a lazy `GroupAssignmentsPanel` alongside; its
 * cold `import()` (30â€“130 ms at rest, 300â€“540 ms under load)
 * otherwise ran inside the test timeout. The module is warmed up; this is not a workaround.
 */
beforeAll(async () => {
  await import('@/features/security/GroupAssignmentsPanel');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SecurityPage: причина вимкненого перемикача алертів доступна без миші', () => {
  it('без пошти: перемикач вимкнений, причина — видимий текст і опис перемикача', async () => {
    stubFetch();
    show();

    await screen.findByText('no.mail');

    const toggle = alertsSwitchOf('no.mail');
    expect(toggle.disabled).toBe(true);

    // Screen reader: the description is bound to the toggle itself (disabled elements
    // stay in the accessibility tree and are read by the reader's navigation).
    expect(description(toggle)).toMatch(/security\.alertsNeedEmail/);

    // Sighted keyboard user: the reason is visible without hovering.
    const reason = document.getElementById(toggle.getAttribute('aria-describedby') ?? '');
    expect(reason).not.toBeNull();
    expect(isShown(reason as HTMLElement)).toBe(true);
  });

  it('з поштою: перемикач активний, причини немає ні на екрані, ні в описі', async () => {
    stubFetch();
    show();

    await screen.findByText('with.mail');

    const toggle = alertsSwitchOf('with.mail');
    expect(toggle.disabled).toBe(false);
    expect(toggle.hasAttribute('aria-describedby')).toBe(false);

    // Exactly one visible reason on the page â€” in the row without an email.
    expect(screen.getAllByText(/security\.alertsNeedEmail/)).toHaveLength(1);
  });
});
