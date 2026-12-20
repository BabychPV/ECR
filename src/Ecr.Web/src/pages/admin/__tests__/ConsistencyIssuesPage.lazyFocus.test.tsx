import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ConsistencyIssuesPage } from '@/pages/admin/ConsistencyIssuesPage';
import { testTheme } from '@/test/render';

/**
 * WCAG 2.4.3: the "Run now" reason (`ReasonModalChunk` in `ConsistencyIssuesPage`, D-132) — pressed EARLIER than the
 * dialog chunk arrived.
 *
 * ⛔ The dialog mounts ALREADY open in the middle of the wait. Focus is returned by `ReasonModal`'s own `useRestoreFocus`: it
 * remembers the opener on the first open commit, when the "Run now" button still has focus.
 *
 * ⚠ The gate is an internal `lazy()` in the mocked component, NOT an `await` in the `vi.mock` factory, and the click happens only after
 * `loaded`: a second `import()` of the same module while the async factory is still running would make vitest return the real module.
 *
 * ⛔ x6 (10.11): NOT `use(promise)`, as in `VersionDiffButton.lateChunk.test.tsx`. Here the wrapper is ALWAYS mounted, so
 * the first `use()` fired already in the retry render after the cold `import()` of the page chunk (the `ReasonModalChunk` lazy).
 * After `open()` React did NOT schedule a retry in that case: the dialog never appeared (not a timeout — 15 s is red too,
 * the component was no longer rendered). Deterministically red locally (Windows, cold import ~2.8 s), green on CI (there
 * a different cold-import order — an assumption); warming up `import()` before `render` also made `use()` green. `lazy()` is the same mechanism
 * as in the product, and React always schedules a retry of the boundary behind it.
 *
 * Mutation proof: remove `useRestoreFocus(opened, returnFocusTo)` from `ReasonModal` — the test is red.
 *
 * ⚠ The catalog is not loaded: `t()` yields `⟦key⟧`.
 */
const chunk = vi.hoisted(() => {
  let release: () => void = () => undefined;
  const ready = new Promise<void>((resolve) => {
    release = resolve;
  });

  return { ready, open: () => release(), loaded: false as boolean };
});

vi.mock('@/shared/ui/ReasonModal', async (importOriginal) => {
  const { createElement, lazy } = await import('react');
  const actual = await importOriginal<typeof import('@/shared/ui/ReasonModal')>();
  const Late = lazy(async () => {
    await chunk.ready;
    return { default: actual.ReasonModal };
  });
  function LateReasonModal(props: Parameters<typeof actual.ReasonModal>[0]): ReturnType<typeof actual.ReasonModal> {
    return createElement(Late, props);
  }

  chunk.loaded = true;

  return { ...actual, ReasonModal: LateReasonModal };
});

const RunNow = '⟦consistency.runNow⟧';

const Finding = {
  id: 7,
  detectedAt: '2026-09-18T03:00:00Z',
  severity: 3,
  ruleCode: 'BROKEN_FK',
  entityType: 'doc.TableRow',
  entityId: 4021,
  message: 'Рядок 4021 посилається на екземпляр таблиці 77 періоду 202601, якого не існує.',
  resolvedAt: null,
  resolvedByUserId: null,
};

function mockApi(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

      if (url.endsWith('/api/v1/me')) {
        return json({
          userId: 1,
          userName: 'admin',
          language: 'en',
          permissions: ['System.ViewHealth', 'System.RunJob'],
          isSimulation: false,
          denies: [],
          grants: {},
          mustChangePassword: false,
          simulatedForUserId: null,
        });
      }

      if (url.includes('/api/v1/consistency/issues')) {
        return json({ items: [Finding], nextCursor: null, totalCount: null });
      }

      throw new Error(`Немає заглушки для ${url}`);
    }),
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('ConsistencyIssuesPage: фокус після закриття причини «Run now», коли чанк запізнився', () => {
  it('клік → чанк приїхав → «Cancel» → фокус знову на «Run now»', async () => {
    mockApi();
    render(
      <MantineProvider theme={testTheme}>
        <MemoryRouter initialEntries={['/admin/consistency']}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <ConsistencyIssuesPage />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    const trigger = await screen.findByRole('button', { name: RunNow });
    await screen.findByText(Finding.message);

    // The wrapper is always mounted — the chunk loads together with the page; click once the factory has finished.
    await waitFor(() => expect(chunk.loaded).toBe(true));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    trigger.focus();
    fireEvent.click(trigger);
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    // The dialog is not there yet: the chunk is "in flight", while `opened` is already `true`.
    expect(screen.queryByRole('dialog')).toBeNull();

    chunk.open();
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));

    fireEvent.click(within(dialog).getByRole('button', { name: /common\.cancel/ }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(trigger));
  });
});
