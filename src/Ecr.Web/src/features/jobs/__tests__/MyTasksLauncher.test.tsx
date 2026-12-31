import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import type { JSX, ReactNode } from 'react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';

/**
 * The "My tasks" button in the header: budget, `L2`, access boundary, badge (`UI-07`).
 *
 * ⛔ How laziness is caught. The `vi.doMock` factory runs when the module is
 * IMPORTED for the first time. A static `import { MyTasksDrawer }` in
 * `MyTasksLauncher.tsx` would evaluate it together with the launcher itself - before
 * rendering - and the first check below would go red. The same approach and the same
 * reason as in `features/search/__tests__/SearchLauncher.lazy.test.tsx`.
 *
 * ⛔ Test order is not significant: `beforeEach` resets the module registry and the flag,
 * re-registers the stub (`vi.doMock`) and imports `MyTasksLauncher`, so
 * each test sees "the drawer is not evaluated yet". Previously the module was evaluated once
 * per file, and a shuffled run (`--sequence.shuffle`, job `shuffle`)
 * went red when the open test ran before the "not evaluated yet" checks.
 */
const probe = vi.hoisted(() => ({ evaluated: false }));

let MyTasksLauncher: typeof import('@/features/jobs/MyTasksLauncher').MyTasksLauncher;

beforeEach(async () => {
  vi.resetModules();
  probe.evaluated = false;
  vi.doMock('@/features/jobs/MyTasksDrawer', () => drawerStub());
  ({ MyTasksLauncher } = await import('@/features/jobs/MyTasksLauncher'));
});

function drawerStub(): Record<string, unknown> {
  probe.evaluated = true;

  return {
    MyTasksDrawer: ({
      opened,
      onClose,
      onExited,
      jobs,
      staleSection,
    }: {
      opened: boolean;
      onClose: () => void;
      onExited?: () => void;
      jobs: readonly { jobId: string }[] | undefined;
      staleSection?: ReactNode;
    }): JSX.Element | null =>
      opened ? (
        <div role="dialog" aria-label="my-tasks-stub">
          <button
            type="button"
            data-stub-close
            onClick={() => {
              onClose();
              onExited?.();
            }}
          />
          {staleSection}
          {(jobs ?? []).map((job) => (
            <span key={job.jobId} data-stub-job={job.jobId} />
          ))}
        </div>
      ) : null,
    myTaskDocumentHref: (id: number): string => `/documents/${String(id)}`,
  };
}

/** The user's own job - exactly what the server would return for `mine=true`. */
const mine = [
  {
    jobCode: 'Ecr.Application.Ports.IExcelExportJob',
    jobId: 'IExcelExportJob#7',
    percent: 40,
    startedAt: '2026-09-22T09:58:00Z',
    state: 'Running',
    updatedAt: '2026-09-22T10:00:00Z',
  },
  {
    jobCode: 'Ecr.Application.Ports.IRecalculationJob',
    jobId: 'IRecalculationJob#3',
    percent: 100,
    startedAt: '2026-09-22T08:00:00Z',
    state: 'Succeeded',
    updatedAt: '2026-09-22T08:30:00Z',
  },
];

/**
 * Someone else's job. The server would return it ONLY for a request without `mine`, and only to someone who
 * has `System.ViewHealth`.
 */
const everyones = [
  ...mine,
  {
    jobCode: 'Ecr.Application.Ports.IExcelImportJob',
    jobId: 'IExcelImportJob#alien',
    percent: 10,
    startedAt: '2026-09-22T09:00:00Z',
    state: 'Running',
    updatedAt: '2026-09-22T09:30:00Z',
  },
];

const requested: string[] = [];

function mockFetch(): void {
  requested.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/jobs')) {
        requested.push(url);

        return Promise.resolve(
          new Response(JSON.stringify(url.includes('mine=true') ? mine : everyones), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      if (url.includes('/api/v1/projects/7/periods')) {
        return Promise.resolve(
          new Response(JSON.stringify({ periods: [{ periodKey: 202610, state: 'Open', isCurrent: true }] }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      if (url.includes('/api/v1/projects')) {
        return Promise.resolve(
          new Response(JSON.stringify({ items: [{ id: 7 }], nextCursor: null, totalCount: 1 }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      if (url.includes('/api/v1/documents')) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [{ id: 9, businessKey: 'AIR-2026-10', resultsStale: true, resultsStaleSince: '2026-10-07T09:30:00Z' }],
              nextCursor: null,
              totalCount: 1,
            }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          ),
        );
      }
      if (url.includes('/api/v1/me/approval-queue')) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [{ documentId: 11, documentKey: 'AIR-2026-09', projectCode: 'AIR', templateCode: 'AIR', sheetDefId: 3, sheetCode: 'Stationary', periodKey: 202609, submittedAt: '2026-10-07T09:30:00Z', submittedByDisplayName: null, stepOrdinal: null, stepCount: null, stepRoleCode: null }],
              nextCursor: null,
            }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          ),
        );
      }

      if (url.includes('/api/v1/me/returned-sheets')) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [{ documentId: 13, documentKey: 'AIR-2026-08', documentNameL10n: null, projectCode: 'AIR', sheetDefId: 4, sheetCode: 'Mobile', sheetNameL10n: { values: { en: 'Mobile' } }, periodKey: 202608, returnedAt: '2026-10-08T09:30:00Z', returnedByDisplayName: 'Olena', reason: 'Fix totals' }],
              nextCursor: null,
            }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          ),
        );
      }

      if (url.includes('/api/v1/me/edit-assignments')) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              assignedToMe: [{ assignmentId: 1, documentId: 5, documentKey: 'D', slice: { monthNumber: 1, periodKey: null, sheetCode: null, tableCode: null }, status: 'Assigned' }],
              awaitingMyValidation: [{ assignmentId: 2, documentId: 6, documentKey: 'E', slice: { monthNumber: 3, periodKey: null, sheetCode: null, tableCode: null }, status: 'Filled' }],
            }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          ),
        );
      }

      return Promise.resolve(new Response(JSON.stringify(null), { status: 404 }));
    }),
  );
}

let client: QueryClient;

function mount(): void {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <MyTasksLauncher />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  requested.length = 0;
  cleanup();
});

describe('кнопка «My tasks» у шапці', () => {
  it('є в шапці без жодної перевірки права і НЕ відкриває шухляду сама (L2)', async () => {
    mockFetch();
    mount();

    /*
          * ⛔ A mirror of the "all roles" requirement (directive No. 15, backend, §BE-08: "the
          * "My tasks" drawer in the header (all roles)"). The component deliberately does not touch either
          * `useSession` or `can(...)`: add a permission condition here - and the button
          * will disappear for someone who has no profile in the test at all, i.e. this line
          * will go red.
     */
    const button = await screen.findByRole('button', { name: '⟦jobs.myTasks⟧' });
    expect(button.getAttribute('aria-haspopup')).toBe('dialog');

        // `L2`: after rendering the drawer is not in the tree at all.
    expect(screen.queryByRole('dialog')).toBeNull();

        // And its module is not even evaluated - the `D-132` budget.
    expect(probe.evaluated).toBe(false);
  });

  it('позначка рахує лише активні ВЛАСНІ задачі, а запит іде з mine=true', async () => {
    mockFetch();
    mount();

    /*
          * ⛔ Mutation proof "the drawer shows other people's jobs". Remove `mine=true`
          * (switch `useMyTasks` to `recentJobsUrl(false)` or build the URL
          * here yourself) - and the stub returns `everyones`, where there are
          * TWO active jobs, not one. Both assertions below fail.
     */
    await waitFor(() => expect(requested.length).toBeGreaterThan(0));
    expect(requested.every((url) => url.includes('mine=true'))).toBe(true);
        // ⛔ F4-01: routine is cut off on the server, BEFORE the 50-row ceiling. Remove `hideRoutine`
        // from `myTasksUrl` - and after ~50 autosaves a finished export drops out of the drawer again.
    expect(requested.every((url) => url.includes('hideRoutine=true'))).toBe(true);

        // ⚠ The key is not in the catalog yet (`09-seed.sql` - a neighbouring PR), and `t()`
        // deliberately does NOT lose parameters: the missing-string marker carries `n=1`.
    const badge = await screen.findByLabelText('⟦jobs.myTasksActive (n=1)⟧');
    expect(badge.getAttribute('data-my-tasks-active')).toBe('1');
    expect(badge.textContent).toBe('1');
  });

  it('«чекають на вас» - ОКРЕМА позначка поруч з активними задачами, а не їх частина (EA-5c)', async () => {
    mockFetch();
    mount();

    /*
          * ✎ D-449: one number "waiting for you" = submitted months (2) + "Pending approval" (1) + "Returned for
          * rework" (1). Mutation: remove any addend in `MyTasksLauncher` - the number is not 4, the test is red.
     */
    const waiting = await screen.findByLabelText('⟦myTasks.waitingBadge (n=4)⟧');
    expect(waiting.getAttribute('data-my-tasks-waiting')).toBe('4');
    expect(waiting.textContent).toBe('4');
        // The badge of active background jobs kept its meaning (1 active), the handover count did not change it.
    expect((await screen.findByLabelText('⟦jobs.myTasksActive (n=1)⟧')).textContent).toBe('1');
  });

  it('клік відкриває шухляду й лише тоді довантажує її модуль', async () => {
    mockFetch();
    mount();

    const button = await screen.findByRole('button', { name: '⟦jobs.myTasks⟧' });
    expect(probe.evaluated).toBe(false);

    /*
          * ⚠ `fireEvent`, not `userEvent` - and this is not style but forced. Under
          * `userEvent.setup()` in this suite the module substitution (`vi.mock`) does NOT reach the
          * dynamic `import()` inside `MyTasksLauncher`: the real drawer ends up in the tree
          * instead of the stub, and the budget check
          * checks something other than what is written. Verified A/B on ONE file: the same
          * click through `fireEvent` gives the stub, through `userEvent` - the real
          * module. The same approach and for the same reason is used by the neighbouring guard
          * `SearchLauncher.lazy.test.tsx`.
     */
    fireEvent.click(button);

    expect(await screen.findByRole('dialog', { name: 'my-tasks-stub' })).toBeTruthy();
    expect(probe.evaluated).toBe(true);

        // Exactly the user's own jobs reached the drawer - there is no one else's among them.
    await waitFor(() => expect(document.querySelectorAll('[data-stub-job]')).toHaveLength(2));
    expect(document.querySelector('[data-stub-job="IExcelImportJob#alien"]')).toBeNull();
  });
});

describe('фокус після закриття шухляди (RC15-E, WCAG 2.4.3)', () => {
  it('після завершення закриття фокус повертається на кнопку «My tasks» (лінивий чанк монтується вже відкритим)', async () => {
    mockFetch();
    mount();

    const button = await screen.findByRole('button', { name: '⟦jobs.myTasks⟧' });
    fireEvent.click(button);
    const dialog = await screen.findByRole('dialog');

        // Focus went into the drawer: otherwise the check below is vacuous.
    const close = dialog.querySelector('[data-stub-close]') as HTMLElement;
    close.focus();
    expect(document.activeElement).not.toBe(button);

    fireEvent.click(close);

    await waitFor(() => expect(document.activeElement).toBe(button));
  });
});

describe('лічильник «чекають на вас» (D-449)', () => {
  it('рахується з першої сторінки без відкриття шухляди: по одному запиту, наступні сторінки не довантажуються', async () => {
    mockFetch();
    const calls: string[] = [];
    const inner = globalThis.fetch;
    vi.stubGlobal(
      'fetch',
      vi.fn((input: RequestInfo | URL) => {
        calls.push(String(input));
        return inner(input);
      }),
    );
    mount();

    expect(await screen.findByLabelText('⟦myTasks.waitingBadge (n=4)⟧')).toBeTruthy();
    expect(calls.filter((url) => url.includes('/api/v1/me/approval-queue'))).toHaveLength(1);
    expect(calls.filter((url) => url.includes('/api/v1/me/returned-sheets'))).toHaveLength(1);
    expect(calls.some((url) => url.includes('cursor='))).toBe(false);
  });
});

describe('лічильник: завдання проєктів (project-window, етап 6)', () => {
  it('завдання проєктів додаються до позначки «чекають на вас» одним запитом першої сторінки', async () => {
    mockFetch();
    const calls: string[] = [];
    const inner = globalThis.fetch;
    vi.stubGlobal(
      'fetch',
      vi.fn((input: RequestInfo | URL) => {
        const url = String(input);
        calls.push(url);
        if (url.includes('/api/v1/me/project-tasks')) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                items: [
                  { kind: 'ActivateProject', projectId: 21, projectCode: 'AIR-2027', year: 2027, returned: 0, submittedNotApproved: 0, streams: 0, calcSubjectId: null, calcSubjectCode: null },
                  { kind: 'AssignYearSource', projectId: 40, projectCode: 'AIR-2027', year: 2027, returned: 0, submittedNotApproved: 0, streams: 2, calcSubjectId: null, calcSubjectCode: null },
                ],
                nextCursor: null,
              }),
              { status: 200, headers: { 'Content-Type': 'application/json' } },
            ),
          );
        }
        return inner(input);
      }),
    );
    mount();

        // 4 (handovers, approvals, returned) + 2 project tasks.
    expect(await screen.findByLabelText('⟦myTasks.waitingBadge (n=6)⟧')).toBeTruthy();
    expect(calls.filter((url) => url.includes('/api/v1/me/project-tasks'))).toHaveLength(1);
  });
});

describe('the counter: permits to renew (F295)', () => {
  function mountFor(permissions: readonly string[], hasMore: boolean, permits?: () => Promise<Response>, nothingElse = false): string[] {
    mockFetch();
    const calls: string[] = [];
    const inner = globalThis.fetch;
    const answer = (body: unknown): Promise<Response> =>
      Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    vi.stubGlobal(
      'fetch',
      vi.fn((input: RequestInfo | URL) => {
        const url = String(input);
        calls.push(url);
        if (url.endsWith('/api/v1/me')) return answer({ userId: 1, permissions, isSimulation: false });
        if (url.includes('/api/v1/me/permit-tasks')) {
          if (permits !== undefined) return permits();
          const items = [-3, 5, 9].map((endsInDays, i) => ({
            id: i + 1, number: `P-${String(i)}`, typeCode: 'AIR', typeNameL10n: { en: 'Air' }, endsOn: '2027-01-10', endsInDays,
          }));

          return answer({ items, hasMore });
        }

        if (!nothingElse || url.includes('/api/v1/jobs')) return inner(input);

        return answer({ items: [], nextCursor: null, totalCount: 0, assignedToMe: [], awaitingMyValidation: [] });
      }),
    );
    mount();

    return calls;
  }

  it('are part of the number, by one request, as many as the drawer shows', async () => {
    const calls = mountFor(['Registry.View', 'Registry.EditData'], false);

    expect(await screen.findByLabelText('⟦myTasks.waitingBadge (n=7)⟧')).toBeTruthy();
    expect(calls.filter((url) => url.includes('/api/v1/me/permit-tasks'))).toHaveLength(1);
    fireEvent.click(screen.getByRole('button', { name: '⟦jobs.myTasks⟧' }));
    await waitFor(() => expect(document.querySelectorAll('[data-expiring-permit]')).toHaveLength(3));
    expect(screen.getByLabelText('⟦myTasks.waitingBadge (n=7)⟧')).toBeTruthy();
  });

  it('say "more" when the server has more', async () => {
    mountFor(['Registry.View', 'Registry.EditData'], true);

    expect(await screen.findByLabelText('⟦myTasks.waitingBadge (n=7+)⟧')).toBeTruthy();
  });

  /** F354: at a large site the search may take long or fail: the number of the others alone would be a wrong one. */
  it.each([
    ['is on its way', () => new Promise<Response>(() => undefined)],
    ['has failed', () => Promise.resolve(new Response('{"status":503}', { status: 503, headers: { 'Content-Type': 'application/problem+json' } }))],
  ])('while their number %s, the number of the others is "at least"', async (_, permits) => {
    mountFor(['Registry.View', 'Registry.EditData'], false, permits);

    expect(await screen.findByLabelText('⟦myTasks.waitingBadge (n=4+)⟧')).toBeTruthy();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.queryByLabelText('⟦myTasks.waitingBadge (n=4)⟧')).toBeNull();
  });

  it('do not keep their old number after a failure', async () => {
    const found = { items: [{ id: 1, number: 'P-1', typeCode: 'AIR', typeNameL10n: { en: 'Air' }, endsOn: '2027-01-10', endsInDays: 3 }], hasMore: false };
    let status = 200;
    mountFor(['Registry.View', 'Registry.EditData'], false, () =>
      Promise.resolve(new Response(JSON.stringify(status === 200 ? found : { status }), { status, headers: { 'Content-Type': 'application/json' } })));
    expect(await screen.findByLabelText('⟦myTasks.waitingBadge (n=5)⟧')).toBeTruthy();

    status = 503;
    await client.invalidateQueries();

    expect(await screen.findByLabelText('⟦myTasks.waitingBadge (n=4+)⟧')).toBeTruthy();
  });

  it('are "?" when they have failed and nothing else waits', async () => {
    mountFor(['Registry.View', 'Registry.EditData'], false, () => Promise.resolve(new Response('{"status":503}', { status: 503 })), true);

    expect(await screen.findByLabelText('⟦myTasks.waitingBadge (n=?)⟧')).toBeTruthy();
  });

  /** F354: the server still searches. What it has found is certain; the drawer must not show it as the whole list. */
  it.each([
    [0, true, '?'],
    [1, true, '1+'],
    [0, false, '4+'],
  ])('%i known while the server still searches (nothing else waits: %s) are "%s"', async (count, nothingElse, shown) => {
    const items = Array.from({ length: count }, (_, i) => ({
      id: i + 1, number: 'P-1', typeCode: 'AIR', typeNameL10n: { en: 'Air' }, endsOn: '2027-01-10', endsInDays: 3,
    }));
    mountFor(['Registry.View', 'Registry.EditData'], false, () =>
      Promise.resolve(new Response(JSON.stringify({ items, hasMore: false, isPartial: true }), { status: 200, headers: { 'Content-Type': 'application/json' } })), nothingElse);

    expect(await screen.findByLabelText(`⟦myTasks.waitingBadge (n=${shown})⟧`)).toBeTruthy();
  });

  it('are neither counted nor asked for when the person may only view permits', async () => {
    const calls = mountFor(['Registry.View'], false);

    expect(await screen.findByLabelText('⟦myTasks.waitingBadge (n=4)⟧')).toBeTruthy();
    await waitFor(() => expect(calls.some((url) => url.endsWith('/api/v1/me'))).toBe(true));
    await new Promise((resolve) => setTimeout(resolve, 20));
    fireEvent.click(screen.getByRole('button', { name: '⟦jobs.myTasks⟧' }));
    expect(await screen.findByRole('dialog', { name: 'my-tasks-stub' })).toBeTruthy();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(calls.some((url) => url.includes('permit'))).toBe(false);
  });
});

describe('перехід із блоку «До погодження»', () => {
  it('клік «Review» закриває шухляду, щоб вона не лишалась поверх документа', async () => {
    mockFetch();
    mount();

    fireEvent.click(await screen.findByRole('button', { name: '⟦jobs.myTasks⟧' }));
    expect(await screen.findByRole('dialog', { name: 'my-tasks-stub' })).toBeTruthy();

    const review = await waitFor(() => {
      const el = document.querySelector('[data-action="review"]');
      expect(el).not.toBeNull();

      return el as HTMLElement;
    });
    fireEvent.click(review);

    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'my-tasks-stub' })).toBeNull());
  });
});

describe('перехід із сусідніх блоків шухляди', () => {
  it.each([
    ['Assigned to me - Open', '[data-testid="my-tasks-assigned"] a[data-action="open"]'],
    ['Awaiting validation - Validate', '[data-testid="my-tasks-validation"] a[data-action="validate"]'],
    ['Awaiting validation - Open', '[data-testid="my-tasks-validation"] a[data-action="open"]'],
    ['Потребують перерахунку - Open', '[data-testid="my-tasks-stale"] a'],
    ['Повернуто на доопрацювання - Відкрити аркуш', '[data-testid="my-tasks-returned"] a[data-action="open-returned"]'],
  ])('клік «%s» закриває шухляду', async (_name, selector) => {
    mockFetch();
    mount();

    fireEvent.click(await screen.findByRole('button', { name: '⟦jobs.myTasks⟧' }));
    expect(await screen.findByRole('dialog', { name: 'my-tasks-stub' })).toBeTruthy();

    const link = await waitFor(() => {
      const el = document.querySelector(selector);
      expect(el).not.toBeNull();

      return el as HTMLElement;
    });
    fireEvent.click(link);

    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'my-tasks-stub' })).toBeNull());
  });
});
