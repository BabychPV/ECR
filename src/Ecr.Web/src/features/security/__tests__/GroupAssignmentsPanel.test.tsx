import { describe, it, expect, afterEach, vi } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import userEvent, { PointerEventsCheckLevel } from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { GroupAssignmentsPanel } from '@/features/security/GroupAssignmentsPanel';
import { withTestDefaults } from '@/test/render';
import type { RoleView } from '@/api/types';

/** Roles of catalog groups: the name next to the SID, revocation, confirmation of a dangerous role. */

const Strings: Record<string, string> = {
  'security.role': 'Role',
  'groupRoles.title': 'Group roles',
  'groupRoles.group': 'Group',
  'groupRoles.revoke': 'Revoke',
  'groupRoles.revoked': 'Revoked',
  'groupRoles.principal': 'Group name or SID',
  'groupRoles.principalHint': 'DOMAIN\\Group or S-1-...',
  'groupRoles.assign': 'Assign role to group',
  'groupRoles.assigned': 'Assigned',
  'groupRoles.assignedNextSignIn': 'Assigned, next sign-in',
  'groupRoles.dangerousTitle': 'Dangerous permissions',
  'groupRoles.assignAnyway': 'Assign anyway',
  'groupRoles.validFrom': 'Valid from',
  'groupRoles.validTo': 'Valid to',
  'groupRoles.validityOrder': 'End before start',
  'groupRoles.empty': 'No group has a role',
  'groupRoles.revokeTitle': 'Revoke {role} from {group}?',
  'groupRoles.revokeText': 'Members lose it',
};

const roles: RoleView[] = [
  { id: 2, code: 'Publishers', isActive: true, isBuiltIn: false, permissions: [], dangerousPermissions: ['Calculation.Publish'] },
];

const json = (body: unknown, status = 200, type = 'application/json'): Response =>
  new Response(body === null ? null : JSON.stringify(body), { status, headers: { 'Content-Type': type } });

function stubFetch(
  onPost: (body: Record<string, unknown>) => Response,
  validity: { validFrom: string | null; validTo: string | null } = { validFrom: null, validTo: null },
): ReturnType<typeof vi.fn> {
  const spy = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Strings });
    if (init?.method === 'POST') return onPost(JSON.parse(String(init.body)) as Record<string, unknown>);
    if (init?.method === 'DELETE') return json(null, 204);
    return json([
      { id: 11, roleId: 2, roleCode: 'Publishers', principalSid: 'S-1-5-21-1-2-3-1105', principalName: 'CORP\\EcrOps', ...validity },
    ]);
  });
  vi.stubGlobal('fetch', spy);
  return spy;
}

async function renderPanel(): Promise<void> {
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <GroupAssignmentsPanel roles={roles} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/*
 * ⛔ Why `userEvent.*` is not used directly here and why fields are taken by label, not
 * by role. The file failed with a timeout (5000 ms) in the full suite under load,
 * while passing alone. Profile of the dates case (`node:inspector`): ~40 % CPU is
 * jsdom's `window.getComputedStyle` (377 of 907 ms), and it comes from TWO
 * places: `getByRole`/`findByRole` (`queryAllByRole` — 359 ms: the role of every
 * node, the "is it hidden" check and the accessible name walk up the ancestors to
 * `<html>`) and the `pointer-events` check in `user-event` before every pointer
 * action; also `userEvent.tab()` builds the list of focusable elements with the same
 * visibility check. In jsdom `getComputedStyle` is not cheap: every call
 * runs the browser's built-in stylesheet through `nwsapi` for the element and its
 * ancestors, and the cache is reset by ANY DOM mutation, i.e. after every
 * render. ⚠ Mantine theme variables are irrelevant here: `withCssVariables={false}`
 * was measured — the share did not change.
 *
 * After the fix the same profile: `getComputedStyle` 56–77 ms, `queryAllByRole`
 * 12–15 ms; what remained is React's own render (~320 ms), i.e. the cost of the component, and
 * not of the test queries. The case alone: 2.4–3.0 s → 0.65–1.2 s.
 *
 *  • `pointerEventsCheck: Never` — the check is empty here: Mantine CSS is not
 *    loaded in tests (`css` is disabled in vitest), so `pointer-events:
 *    none` has nowhere to come from, while the cost is a walk up the ancestors on every action.
 *  • `delay: null` — no `setTimeout` between actions: under load every
 *    timer is late, and the subject of these cases is not typing speed.
 *  • Fields via `getByLabelText`: the "label → field" link is verified just the same,
 *    but without walking the whole tree computing styles.
 *  • No `userEvent.tab()` between dates: `DateInput` puts the parsed date into state
 *    already on `change`, not on blur, — "End before start" appears
 *    even without it (the case proves this: the message is awaited with `findByText`).
 *  • The "Assign role to group" button is found ONCE: the node is the same across all
 *    renders, and a repeated `getByRole` after the dropdowns are opened is
 *    the most expensive query of the case.
 */
const user = (): ReturnType<typeof userEvent.setup> =>
  userEvent.setup({ delay: null, pointerEventsCheck: PointerEventsCheckLevel.Never });

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('GroupAssignmentsPanel', () => {
  it('показує імʼя поруч із SID і відкликає призначення за його Id', async () => {
    const fetchSpy = stubFetch(() => json({}, 201));
    await renderPanel();

    expect(await screen.findByText('CORP\\EcrOps')).not.toBeNull();
    expect(screen.getByText('S-1-5-21-1-2-3-1105')).not.toBeNull();

    await user().click(screen.getByRole('button', { name: 'Revoke' }));

    // ⛔ R-06/X-01: the first click only ASKS — with the role and group names.
    expect(await screen.findByText('Revoke Publishers from CORP\\EcrOps?')).not.toBeNull();
    expect(fetchSpy.mock.calls.some(([, init]) => (init as RequestInit | undefined)?.method === 'DELETE')).toBe(false);

    await user().click(screen.getByTestId('confirm-verb'));

    await waitFor(() => {
      const call = fetchSpy.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === 'DELETE');
      expect(String(call?.[0])).toContain('/api/v1/security/group-assignments/11');
    });
  });

  // ✎ C-07 (P-1206-FULL-UI-PASS): the role list shows the name in the interface language, not the code. Mutation (local):
  // `label: role.code` in `GroupAssignmentsPanel` — the "Land approver" option is gone, the test is red.
  it('C-07: список ролей показує назви, а не коди', async () => {
    stubFetch(() => json({}, 201));
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');
    const named: RoleView[] = [
      { id: 3, code: 'LandApprover', isActive: true, isBuiltIn: false, permissions: [], dangerousPermissions: [] },
      { id: 4, code: 'Auditor', nameL10n: { values: { en: 'Audit reader' } }, isActive: true, isBuiltIn: true, permissions: [], dangerousPermissions: [] },
    ];

    render(
      <MantineProvider theme={withTestDefaults(theme)}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <GroupAssignmentsPanel roles={named} />
        </QueryClientProvider>
      </MantineProvider>,
    );

    await user().click(screen.getByLabelText('Role'));
    expect(await screen.findByRole('option', { name: 'Land approver' })).not.toBeNull();
    expect(screen.getByRole('option', { name: 'Audit reader' })).not.toBeNull();
    expect(screen.queryByRole('option', { name: 'LandApprover' })).toBeNull();
  });

  it('скасування підтвердження не відкликає нічого (R-06)', async () => {
    const fetchSpy = stubFetch(() => json({}, 201));
    await renderPanel();

    await screen.findByText('CORP\\EcrOps');
    await user().click(screen.getByRole('button', { name: 'Revoke' }));
    await user().click(await screen.findByTestId('confirm-cancel'));

    await waitFor(() => expect(screen.queryByTestId('confirm-verb')).toBeNull());
    expect(fetchSpy.mock.calls.some(([, init]) => (init as RequestInit | undefined)?.method === 'DELETE')).toBe(false);
  });

  it('порожній перелік — окреме речення, а не голий заголовок таблиці (X-14)', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) =>
        String(input).includes('/ui-strings/')
          ? json({ languageCode: 'en', revision: 1, strings: Strings })
          : json([]),
      ),
    );
    await renderPanel();

    expect(await screen.findByText('No group has a role')).not.toBeNull();
    expect(screen.queryByRole('columnheader', { name: 'Group' })).toBeNull();
  });

  it('небезпечна роль: 409 показує права, і лише «Assign anyway» шле confirmDangerous', async () => {
    const posted: Record<string, unknown>[] = [];
    stubFetch((body) => {
      posted.push(body);
      return body['confirmDangerous'] === true
        ? json({ id: 12, principalSid: 'S-1-5-32-544', principalName: null, effectiveAfterNextSignIn: true }, 201)
        : json(
            {
              title: 'Conflict',
              status: 409,
              detail: 'Dangerous',
              errorCode: 'ECR-SEC-0409',
              correlationId: 'c-1',
              dangerousPermissions: ['Calculation.Publish'],
            },
            409,
            'application/problem+json',
          );
    });
    await renderPanel();
    const u = user();
    const assign = screen.getByRole('button', { name: 'Assign role to group' });

    await u.click(screen.getByLabelText('Role'));
    await u.click(await screen.findByRole('option', { name: 'Publishers' }));
    // The subject of the case is the confirmation of a dangerous role, not character-by-character input.
    fireEvent.change(screen.getByLabelText(/Group name or SID/), { target: { value: 'S-1-5-32-544' } });
    await u.click(assign);

    expect(await screen.findByText('Calculation.Publish')).not.toBeNull();
    expect(posted).toEqual([{ roleId: 2, principal: 'S-1-5-32-544', confirmDangerous: false }]);

    await u.click(screen.getByRole('button', { name: 'Assign anyway' }));

    await waitFor(() => expect(posted.at(-1)).toEqual({ roleId: 2, principal: 'S-1-5-32-544', confirmDangerous: true }));
  });

  it('вікно чинності: дата без години, а безстрокова межа — «…», не «—»', async () => {
    stubFetch(() => json({}, 201), { validFrom: '2026-03-01', validTo: null });
    await renderPanel();

    const row = (await screen.findByText('CORP\\EcrOps')).closest('tr');
    const from = row?.querySelector('time');

    expect(from?.getAttribute('datetime')).toBe('2026-03-01');
    expect(from?.textContent).toContain('2026');
    // There is no hour in the data: `DateOnly` on the server, so it cannot be on the screen either.
    expect(from?.textContent).not.toMatch(/\d:\d\d/);

    const open = row?.querySelector('[data-timestamp="none"]');
    expect(open?.textContent).toBe('…');
    expect(row?.textContent).not.toContain('—');
  });

  describe('дата в запиті — та сама доба, яку обрано', () => {
    // Converting a day to `YYYY-MM-DD` (local day, not UTC) — `shared/format/__tests__/dateOnly.test.ts`.

    it('форма шле validFrom/validTo як YYYY-MM-DD, а «to раніше from» не відправляється', async () => {
      const posted: Record<string, unknown>[] = [];
      stubFetch((body) => {
        posted.push(body);
        return json({ id: 13, principalSid: 'S-1-5-32-544', principalName: null, effectiveAfterNextSignIn: false }, 201);
      });
      await renderPanel();
      const u = user();
      const assign = screen.getByRole('button', { name: 'Assign role to group' });
      // ⛔ `findBy`: the date fields are a lazy chunk (`lazy(DateInput)`). `getBy` saw them only when the
      // chunk had already been warmed by a neighbouring test, and under `--sequence.shuffle` it went red first in the file.
      const validTo = await screen.findByLabelText('Valid to');

      await u.click(screen.getByLabelText('Role'));
      await u.click(await screen.findByRole('option', { name: 'Publishers' }));
      // ⚠ Dates are entered with `fireEvent.change`, not character-by-character `userEvent.type`:
      // the subject of the case is the FORMAT of the sent body, not the input. Five fields of
      // ten characters each ate almost the whole vitest ceiling (5000 ms), and the case failed
      // by timeout in the full suite under load, while passing alone.
      fireEvent.change(screen.getByLabelText(/Group name or SID/), { target: { value: 'S-1-5-32-544' } });
      fireEvent.change(screen.getByLabelText('Valid from'), { target: { value: '2026-03-10' } });
      fireEvent.change(validTo, { target: { value: '2026-03-01' } });

      expect(await screen.findByText('End before start')).not.toBeNull();
      expect(assign).toHaveProperty('disabled', true);

      fireEvent.change(validTo, { target: { value: '2026-03-31' } });
      await u.click(assign);

      await waitFor(() =>
        expect(posted).toEqual([
          { roleId: 2, principal: 'S-1-5-32-544', confirmDangerous: false, validFrom: '2026-03-10', validTo: '2026-03-31' },
        ]),
      );
    });
  });

  it('перелік не приїхав — причина з кодом, а НЕ порожня таблиця «нічого не призначено»', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) =>
      String(input).includes('/ui-strings/')
        ? json({ languageCode: 'en', revision: 1, strings: Strings })
        : json({ type: 'about:blank', title: 'Error', status: 500, errorCode: 'ECR-SYS-0500', correlationId: 'c' }, 500, 'application/problem+json'),
    ));
    await renderPanel();

    expect((await screen.findByRole('alert')).textContent ?? '').toContain('ECR-SYS-0500');
    // ⛔ After the banner: the headings of an empty table are exactly the "normal empty state".
    expect(screen.queryByRole('table')).toBeNull();
    // The assignment form does not depend on the list and stays.
    expect(screen.getByRole('button', { name: 'Assign role to group' })).not.toBeNull();
  });
});
