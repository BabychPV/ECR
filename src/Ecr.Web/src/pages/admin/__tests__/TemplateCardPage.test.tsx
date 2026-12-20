import { readFileSync } from 'node:fs';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { Notifications, notifications } from '@mantine/notifications';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX } from 'react';
import { TemplateCardPage } from '@/pages/admin/TemplateCardPage';
import { useSession } from '@/shared/session/useSession';
import { testTheme } from '@/test/render';

/**
 * Template card (`UI-09`, directive no. 15 §4).
 *
 * ⛔ The test was written BEFORE the page and on an empty tree it was red in exactly
 * this way: `Failed to resolve import "@/pages/admin/TemplateCardPage"` — the file
 * did not exist, and none of the claims below was executed.
 *
 * ⛔ What exactly is proven here, not merely illustrated:
 *
 *  1. **The archive button does not exist until the dependents count has arrived.** An action
 *     shown earlier than the number for the sake of which it is pressed is a blind
 *     decision (`templateApi.ts`: «the archive screen must not show the button
 *     earlier than the number»). And BOTH sides: when the number arrived — the button IS there,
 *     otherwise one could «fix» it with a button hidden forever.
 *  2. **Failure ≠ empty** (`L10`): `404 ECR-TMPL-0404` gives an `ErrorAlert` with
 *     the code and «retry», not an empty card with buttons.
 *  3. **The code is immutable**: it is on screen as `CodeText`, and there is no input field
 *     for it anywhere.
 *  4. **Archiving goes through confirmation** (`L6`): the click itself sends nothing,
 *     the dialog title holds the template NAME, focus is on «Cancel».
 *  5. **Undo is not silent**: after archiving, «undo» really calls
 *     `POST …/restore` — the server can do this action, which is why §6 allows it here.
 *  6. **`L1`**: exactly one `filled` button on the screen.
 *
 * ⚠ Labels are matched against catalog KEYS (`⟦templates.archive⟧`): the catalog is
 * not loaded in this suite, and `t()` returns the marked key — the same
 * technique as in `PeriodsPage.archiveConfirm.test.tsx`.
 */
const Card = {
  code: 'TPL-EMIS',
  createdAt: '2026-01-01T00:00:00Z',
  dependents: { documents: 5, projects: 2, publishedVersions: 1, versions: 3 },
  id: 7,
  isActive: true,
  nameL10n: { values: { en: 'Stationary sources' } },
};

/**
 * ⛔ The sum of dependents is 7, while `projects` is 2 and `documents` is 5: NEITHER
 * component equals the sum. Otherwise the mutation `projects + documents` →
 * `projects` would have left the test green — i.e. it would not have been proof (lesson of the day:
 * a mutation that does not change the path of the checked value proves nothing).
 */
const DependentWorkTotal = '7';

interface Stub {
  readonly calls: string[];
  archiveCalls: number;
  restoreCalls: number;
  renameBodies: string[];
  /** The next response to `GET /templates/{id}`: a card or a failure. */
  cardFails: boolean;
  /** How many card requests are held (not resolved) — for the «still in flight» state. */
  holdCard: boolean;
  archiveConflict: boolean;
}

function problem(status: number, errorCode: string, messageKey: string, detail: string): Response {
  return new Response(
    JSON.stringify({
      title: errorCode === 'ECR-TMPL-0404' ? 'Template not found' : 'Template is frozen',
      status,
      errorCode,
      correlationId: 'cid-test-0001',
      detail,
      messageKey,
    }),
    { status, headers: { 'Content-Type': 'application/problem+json' } },
  );
}

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

function respond(options?: Partial<Pick<Stub, 'cardFails' | 'holdCard' | 'archiveConflict'>>): Stub {
  const state: Stub = {
    calls: [],
    archiveCalls: 0,
    restoreCalls: 0,
    renameBodies: [],
    cardFails: options?.cardFails ?? false,
    holdCard: options?.holdCard ?? false,
    archiveConflict: options?.archiveConflict ?? false,
  };

  let archived = false;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      state.calls.push(`${method} ${url}`);

      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Template.Edit'],
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      if (url.endsWith('/archive')) {
        state.archiveCalls += 1;

        // ⚠ The failure code is from the `ErrorCodes.cs` catalog: it is `ECR-TMPL-0409`
        // that the server returns on repeated archiving.
        if (state.archiveConflict) {
          return problem(
            409,
            'ECR-TMPL-0409',
            'err.ECR-TMPL-0409.templateAlreadyArchived',
            'Template "TPL-EMIS" is already archived.',
          );
        }

        archived = true;

        return json({ ...Card, isActive: false });
      }

      if (url.endsWith('/restore')) {
        state.restoreCalls += 1;
        archived = false;

        return json({ ...Card, isActive: true });
      }

      if (/\/api\/v1\/templates\/\d+$/.test(url)) {
        if (method === 'PUT') {
          state.renameBodies.push(String(init?.body ?? ''));

          return json({ ...Card, nameL10n: { values: { en: 'Renamed' } } });
        }

        if (state.cardFails) {
          return problem(
            404,
            'ECR-TMPL-0404',
            'err.ECR-TMPL-0404.template',
            'Template 7 was not found.',
          );
        }

        // ⚠ A response that NEVER arrives: the state «the dependents count is still in flight».
        if (state.holdCard) return new Promise<Response>(() => {});

        return json({ ...Card, isActive: !archived });
      }

      if (url.includes('/api/v1/languages')) {
        return json([{ code: 'en', nameNative: 'English', isDefault: true }]);
      }

      return json(null);
    }),
  );

  return state;
}

/**
 * The session probe is visible proof that `/me` is already in the cache.
 *
 * ⛔ Not a convenience. The check «the archive button is not there yet» WITHOUT it is green for
 * the wrong reason: until `/me` arrived, `can(...)` returns `false`, and
 * the button is absent for lack of a PERMISSION, not for lack of the dependents count. The mutation
 * `showActions = data !== undefined && editable` → `= editable` showed this:
 * that check stayed green, i.e. it was not proof.
 */
function SessionProbe(): JSX.Element {
  const session = useSession();

  return <span data-testid="session">{session.data === undefined ? 'pending' : 'ready'}</span>;
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      {/* ⚠ `Notifications` is not decoration of the suite: the «undo» toast is the only
          place where the cancel action lives, and without this node the check
          «Undo really calls restore» would be checking emptiness. */}
      <Notifications />
      <MemoryRouter initialEntries={['/admin/templates/7']}>
        <QueryClientProvider client={client}>
          <SessionProbe />
          <Routes>
            <Route path="/admin/templates/:id" element={<TemplateCardPage />} />
          </Routes>
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

beforeEach(() => {
  notifications.cleanQueue();
  notifications.clean();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

// ⚠ The same as in the neighbouring suites of this folder: the test environment is slow.
const SlowEnvTimeout = 400_000;

/** b4b (KIT §1.2): card actions, other than the main one, are in the «More» menu of the header. */
async function findMoreItem(name: RegExp): Promise<HTMLElement> {
  const more = await screen.findByRole('button', { name: 'More' }, { timeout: SlowEnvTimeout });
  if (more.getAttribute('aria-expanded') !== 'true') fireEvent.click(more);

  return screen.findByRole('menuitem', { name }, { timeout: SlowEnvTimeout });
}

describe('TemplateCardPage: картка шаблону (UI-09)', () => {
  it(
    'показує назву, код як CodeText і СУМУ залежних робіт',
    async () => {
      respond();
      show();

      expect(
        await screen.findByRole('heading', { name: 'Stationary sources' }, { timeout: SlowEnvTimeout }),
      ).toBeDefined();

      // ⛔ The code is a business key: it is visible and NOT editable. There is no input field
      // with the code on the screen at all.
      const code = document.querySelector('[data-code-text]');
      expect(code?.textContent).toBe('TPL-EMIS');
      expect(
        screen.queryAllByRole('textbox').some((field) => (field as HTMLInputElement).value === 'TPL-EMIS'),
      ).toBe(false);

      // ⛔ Exactly the SUM (2 + 5), not any of the components.
      expect(screen.getByText(DependentWorkTotal)).toBeDefined();
    },
    SlowEnvTimeout,
  );

  it(
    'доки число залежних не приїхало — кнопки архівування немає; коли приїхало — Є',
    async () => {
      respond({ holdCard: true });
      show();

      // The page is already mounted, and the PERMISSION is already read — the button is absent exactly
      // because the dependents count has not arrived, not because the permission is missing.
      await screen.findByRole('status', {}, { timeout: SlowEnvTimeout });
      await waitFor(
        () => {
          expect(screen.getByTestId('session').textContent).toBe('ready');
        },
        { timeout: SlowEnvTimeout },
      );

      // b4b: rename and archive are in the «More» menu; without the permission there is no menu at all.
      expect(screen.queryByRole('button', { name: 'More' })).toBeNull();

      vi.unstubAllGlobals();
      respond();
      show();

      // ⛔ Mirror: otherwise one could «fix» it with a button hidden forever.
      expect(
        await findMoreItem(/templates\.archive/i),
      ).toBeDefined();
    },
    SlowEnvTimeout,
  );

  it(
    'L10: відмова картки — ErrorAlert із кодом і «повторити», а не порожня картка',
    async () => {
      respond({ cardFails: true });
      show();

      const alert = await screen.findByRole('alert', {}, { timeout: SlowEnvTimeout });

      expect(within(alert).getByText('ECR-TMPL-0404')).toBeDefined();
      expect(within(alert).getByRole('button', { name: /common\.retry/i })).toBeDefined();

      // ⛔ An empty card would be worse than a failure: neither a code nor actions.
      expect(document.querySelector('[data-code-text]')).toBeNull();
      expect(screen.queryByRole('button', { name: 'More' })).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'L6: клік «архівувати» САМ не шле запит; у заголовку діалогу — назва шаблону; фокус на Cancel',
    async () => {
      const state = respond();
      const user = userEvent.setup();
      show();

      const button = await findMoreItem(/templates\.archive/i);
      await user.click(button);

      expect(state.archiveCalls).toBe(0);

      const dialog = await screen.findByRole('dialog', {}, { timeout: SlowEnvTimeout });

      // ⛔ The object name in the title, not «are you sure?».
      expect(within(dialog).getByText(/Stationary sources/)).toBeDefined();

      // ⛔ Focus is on the safe action (`ConfirmModal`, rule L6).
      await waitFor(
        () => {
          expect(document.activeElement).toBe(within(dialog).getByTestId('confirm-cancel'));
        },
        { timeout: SlowEnvTimeout },
      );
    },
    SlowEnvTimeout,
  );

  it(
    'підтвердження архівує один раз, а «назад» кличе restore',
    async () => {
      const state = respond();
      const user = userEvent.setup();
      show();

      await user.click(
        await findMoreItem(/templates\.archive/i),
      );

      const dialog = await screen.findByRole('dialog', {}, { timeout: SlowEnvTimeout });
      await user.click(within(dialog).getByTestId('confirm-verb'));

      await waitFor(() => expect(state.archiveCalls).toBe(1), { timeout: SlowEnvTimeout });

      // ⛔ Undo is not silent: the button really calls the server «undo» action.
      const undo = await screen.findByRole(
        'button',
        { name: /templates\.undo/i },
        { timeout: SlowEnvTimeout },
      );
      await user.click(undo);

      await waitFor(() => expect(state.restoreCalls).toBe(1), { timeout: SlowEnvTimeout });
    },
    SlowEnvTimeout,
  );

  it(
    'ECR-TMPL-0409 на архівуванні не робить вигляду, що шаблон архівовано',
    async () => {
      const state = respond({ archiveConflict: true });
      const user = userEvent.setup();
      show();

      await user.click(
        await findMoreItem(/templates\.archive/i),
      );

      const dialog = await screen.findByRole('dialog', {}, { timeout: SlowEnvTimeout });
      await user.click(within(dialog).getByTestId('confirm-verb'));

      await waitFor(() => expect(state.archiveCalls).toBe(1), { timeout: SlowEnvTimeout });

      // ⛔ A failure is not «undo»: offering to cancel an action that did not happen
      // would mean promising a request that never made sense.
      expect(state.restoreCalls).toBe(0);
      expect(
        await findMoreItem(/templates\.archive/i),
      ).toBeDefined();
      expect(screen.queryByRole('menuitem', { name: /templates\.restore/i })).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'перейменування надсилає nameL10n і живе в адресі (?dialog=rename)',
    async () => {
      const state = respond();
      const user = userEvent.setup();
      show();

      const renameButton = await findMoreItem(/templates\.rename/i);
      await user.click(renameButton);

      const dialog = await screen.findByRole('dialog', {}, { timeout: SlowEnvTimeout });
      const field = await within(dialog).findByRole('textbox', {}, { timeout: SlowEnvTimeout });

      await user.clear(field);
      await user.type(field, 'Renamed');
      await user.click(within(dialog).getByRole('button', { name: /common\.save/i }));

      await waitFor(() => expect(state.renameBodies).toHaveLength(1), { timeout: SlowEnvTimeout });
      expect(JSON.parse(state.renameBodies[0] ?? '{}')).toEqual({ nameL10n: { en: 'Renamed' } });
    },
    SlowEnvTimeout,
  );

  it('маршрут `/admin/templates/:id` справді МОНТУЄ цю сторінку', () => {
    /*
     * ⛔ A page not hooked into the router passes all the tests of this file:
     * they mount the component directly. The drift guard (`app/__tests__/routes
     * .test.ts`) is silent too — it discards paths with `:`. That is, without this
     * check the card could stay unreachable from the product, and no gate
     * would see it — exactly the state in which, before this PR, lived
     * `templateApi.ts`.
     *
     * ⚠ The source is read as TEXT, not imported — for the same reason
     * as named in `routes.test.ts`: `createBrowserRouter` runs at
     * module level and pulls in `AppLayout` with its whole tree, so the check
     * would go red from any incompatibility in someone else's component.
     */
    const router = readFileSync(path.resolve(process.cwd(), 'src/app/router.tsx'), 'utf8');

    expect(router).toContain("path: 'templates/:id'");
    expect(router).toMatch(/index:\s*true,\s*\n\s*element:\s*guarded\([^)]*<TemplateCardPage \/>\)/);
  });

  it(
    'L1: на екрані рівно одна головна (filled) кнопка',
    async () => {
      respond();
      show();

      await screen.findByRole('heading', { name: 'Stationary sources' }, { timeout: SlowEnvTimeout });

      await waitFor(
        () => {
          expect(document.querySelectorAll('button[data-variant="filled"]')).toHaveLength(1);
        },
        { timeout: SlowEnvTimeout },
      );
    },
    SlowEnvTimeout,
  );
});
