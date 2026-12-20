import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { notifications } from '@mantine/notifications';
import { loadCatalog } from '@/shared/i18n';
import { RegistriesPage } from '../RegistriesPage';
import { testTheme } from '@/test/render';

/**
 * UI audit, lane 4: Â«Creating a registry with an invalid code (spaces/
 * punctuation) fails completely silently — no error shown at all»
 * (`docs/build/audit-drafts/lane4-new-registry-invalid-code-silent-
 * failure.md`, severity High).
 *
 * âœŽ Here the registry picker in the header (`Select`) used to be stubbed with a light `<select>`
 * as "the one that hangs under jsdom" (`Q-299`). The cause of the hang was found and
 * eliminated (jsdom â†” nwsapi recursion on stateful pseudo-classes â€” see the comment in
 * `src/test/setup.ts`); the real `Select` is rendered here with no change to the
 * assertions.
 */

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }));

const SeededStrings: Record<string, string> = {
  'registries.title': 'Registries',
  'registries.pick': 'Pick a registry',
  'registries.newRegistry': 'New registry',
  'registries.newRegistryTitle': 'New registry',
  'registries.code': 'Code',
  'registries.registryCodeHint': 'Latin letters, digits and underscore; cannot be changed later.',
  'registries.name': 'Name',
  'registries.temporalField': 'Temporal',
  'registries.temporalFieldHint': 'Records carry a validity window.',
  'common.save': 'Save',
  'common.cancel': 'Cancel',
};

const me = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Registry.EditDefinition'],
  simulatedForUserId: null,
  userId: 1,
  userName: 'bootstrap',
};

const invalidCodeProblem = {
  type: 'https://ecr.example.com/errors/ECR-CFG-0422',
  title: 'ECR-CFG-0422',
  status: 422,
  detail:
    'Код «LANE4 bad code!» недопустимий: дозволені латинські літери, цифри й підкреслення, ' +
    'перший символ — літера, довжина до 64.',
  instance: '/api/v1/registries',
  errorCode: 'ECR-CFG-0422',
  correlationId: '17aafd06-ea7e-48ac-8be8-212620ab301b',
};

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';

      if (url.includes('/ui-strings/')) {
        return new Response(
          JSON.stringify({ languageCode: 'en', revision: 1, strings: SeededStrings }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (url.includes('/api/v1/me')) {
        return new Response(JSON.stringify(me), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/registries') && method === 'GET') {
        return new Response(JSON.stringify([]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/registries') && method === 'POST') {
        return new Response(JSON.stringify(invalidCodeProblem), {
          status: 422,
          headers: { 'Content-Type': 'application/problem+json' },
        });
      }

      return new Response(JSON.stringify(null), { status: 200 });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <RegistriesPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.mocked(notifications.show).mockClear();
});

describe('RegistriesPage: невдале заведення довідника показує помилку (lane4)', () => {
  it('422 ECR-CFG-0422 на "New registry" показує тост, а не мовчить', async () => {
    mockFetch();
    await loadCatalog('en', 'private');

    show();

    // âœŽ U-18: the submit button is no longer called "New registry" (like the
    // open button) â€” it is "Save", as in "New project". Same scenario.
    fireEvent.click(await screen.findByRole('button', { name: 'New registry' }));

    const dialog = await screen.findByRole('dialog');

    const codeInput = within(dialog).getByLabelText(/^Code/);
    fireEvent.change(codeInput, { target: { value: 'LANE4 bad code!' } });
    fireEvent.change(within(dialog).getByLabelText(/^Name/), {
      target: { value: '[LANE-4] Bad Code Test' },
    });

    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));

    // â›” Mutation proof (RED on the unfixed code): before the fix this request
    // got a 422 and showed NOTHING â€” neither a toast nor an inline error.
    await waitFor(() => {
      expect(notifications.show).toHaveBeenCalled();
    });

    const call = vi.mocked(notifications.show).mock.calls[0]?.[0] as { message: string };

    /*
     * âœŽ 2026-09-20, BEHAVIOR CHANGE â€” not a locator tweak. Here stood
     * `toContain('LANE4 bad code!')`, i.e. it checked that the server's RAW `detail`
     * reaches the screen. Since the human decision
     * "remove Ukrainian â€” it must depend on the selected language", the raw
     * `detail` is not shown: `ECR-CFG-0422` is NOT yet among the throws the server
     * marks with `messageKey`, so its sentence stays Ukrainian.
     *
     * â›” The subject of the test has not changed or weakened: it is that the failure does not
     * vanish SILENTLY. The toast is there and contains the code â€” so a support
     * request stays unambiguous, and the user does not see a language that
     * does not exist in the product.
     */
    expect(call.message).toContain('ECR-CFG-0422');

    /*
     * â›” The main NEW assertion, and it is the one that goes red on the mutation "restore
     * showing `detail`": there is no Ukrainian on the screen.
     */
    expect(call.message).not.toContain('LANE4 bad code!');
    expect(call.message).not.toMatch(/[а-яіїєґ]/i);
  });
});
