import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import type { ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { Notifications, notifications } from '@mantine/notifications';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';

/**
 * B46(2), live pass W15s: the F9 / "Recalculate" toast showed the raw job identifier
 * ("Recalculation queued as job Recalculation-doc96-p202610-s218-…") — `humanizeJobId` does not recognize such
 * a form and returns it as is. Now the toast only says that the sheet recalculation is queued;
 * the way to the task is a link to `/admin/jobs?id=…`, and only with `System.ViewHealth` (the route
 * `/admin/jobs` is closed by this right — without it the link would lead to 403).
 *
 * B98(2): navigation is an ordinary link by `href` (full page load), without `UNSAFE_NavigationContext`;
 * both inside the router and outside it (toasts, `DocumentActionBar`) the behaviour is the same: the click is not intercepted, the toast hides.
 * The application's `router.navigate` is unavailable — `features` do not import `app` (`ClientLayerRulesTests`).
 */
const SheetActionsSource = readFileSync(resolve(__dirname, '../SheetActions.tsx'), 'utf8');

const RawJobId = 'Recalculation-doc96-p202610-s218-0f3c9a7d2b6e4c1a8d5f7e9b3a1c2d4e';
const JobTo = `/admin/jobs?id=${encodeURIComponent(RawJobId)}`;

const QueuedText = /Sheet recalculation queued|workflow\.sheetRecalcQueued/i;
const OpenJobLink = /open in the job queue|registries\.impact\.openJob/i;

function mockFetch(permissions: string[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 9,
          userName: 'tester',
        });
      }
      if (url.includes('/recalculate')) return json({ jobId: RawJobId }, 202);
      if (url.includes('/api/v1/jobs/')) {
        return json({ jobId: RawJobId, state: 'Running', percent: 10, message: null, error: null });
      }

      return json(null);
    }),
  );
}

function show(routed: boolean): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const actions = <SheetActions documentId={96} sheetDefId={218} periodKey={202610} state="Draft" />;

  const body: ReactNode = routed ? (
    <MemoryRouter initialEntries={['/documents/96']}>
      <Routes>
        <Route path="/documents/96" element={actions} />
      </Routes>
    </MemoryRouter>
  ) : (
    actions
  );

  render(
    <MantineProvider>
      <Notifications />
      <QueryClientProvider client={client}>{body}</QueryClientProvider>
    </MantineProvider>,
  );
}

async function pressF9(): Promise<void> {
  await screen.findByRole('button', { name: /recalculate/i });
  fireEvent.keyDown(document.body, { key: 'F9', code: 'F9' });
}

afterEach(() => {
  notifications.clean();
  vi.unstubAllGlobals();
});

describe('SheetActions: тост F9 без сирого id задачі (B46(2))', () => {
  it('тост каже «перерахунок аркуша в черзі» і не містить ідентифікатора задачі', async () => {
    mockFetch(['Document.View']);
    show(false);
    await pressF9();

    // Any queueing toast — both the old and the new text contain "queued".
    const toast = await screen.findByText(/queued/i);
    // ⛔ RED before the fix: the toast was `workflow.recalcQueued` with `{job}` = the raw `Recalculation-doc96-…`.
    expect(toast.textContent).not.toContain('doc96');
    expect(document.body.textContent).not.toContain(RawJobId);
    expect(toast.textContent).toMatch(QueuedText);
  });

  it('без System.ViewHealth — посилання на задачу немає (не шлях у 403)', async () => {
    mockFetch(['Document.View']);
    show(true);
    await pressF9();

    await screen.findByText(QueuedText);
    expect(screen.queryByRole('link', { name: OpenJobLink })).toBeNull();
  });

  it.each([
    ['у роутері', true],
    ['поза роутером (тости, DocumentActionBar)', false],
  ])('з System.ViewHealth %s — посилання на саме цю задачу, клік не перехоплено, тост ховається (B98(2))', async (_name, routed) => {
    mockFetch(['Document.View', 'System.ViewHealth']);
    show(routed);
    await pressF9();

    const link = await screen.findByRole('link', { name: OpenJobLink });
    expect(link.getAttribute('href')).toBe(JobTo);
    // B107(a): a new tab — the sheet stays open; noopener — the jobs page cannot reach window.opener.
    expect(link.getAttribute('target')).toBe('_blank');
    expect(link.getAttribute('rel')).toContain('noopener');

    // ⛔ RED before B98(2): inside the router the click was intercepted by the navigator with `UNSAFE_NavigationContext` (preventDefault).
    // jsdom itself does not perform navigation ("Not implemented: navigation") — we check that the browser is not forbidden from doing it.
    const notPrevented = fireEvent.click(link);

    expect(notPrevented).toBe(true);
    await waitFor(() => expect(screen.queryByRole('link', { name: OpenJobLink })).toBeNull());
  });

  it('без нестабільного API роутера (B98(2))', () => {
    expect(SheetActionsSource).not.toMatch(/import\s*\{[^}]*\bUNSAFE_/);
  });
});
