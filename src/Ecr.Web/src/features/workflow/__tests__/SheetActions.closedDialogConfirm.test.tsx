import type { JSX } from 'react';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { settleAndFlushEdits } from '@/features/grid/settleEdits';
import { StubReason } from '@/test/alwaysMountedDialogs';
import { LazyConfirmModal, LazyReasonModal } from '../lazyDialogs';
import { SheetActions } from '../SheetActions';

/**
 * B145: a confirmation dialog that is already CLOSING does not perform the action a second time.
 *
 * ⛔ A product defect. After the server's response the dialog closes (`opened = false`), and the owner clears
 * the busy state (`useSettledAction`, `isPending`) — but `Modal` stays ~200 ms in the DOM for the
 * closing animation, and its confirm button kept calling `onConfirm`. Probe (instant server response,
 * a click every 50 ms on the closing dialog's button): 5 `POST …/submit` instead of one. For a human
 * a double click slower than the server response is enough. The protection is in the wrappers
 * `lazyDialogs.tsx` (one for all the dialogs that go through them).
 *
 * ⚠ No dependence on time: the dialogs are replaced by buttons that are always in the DOM
 * (`@/test/alwaysMountedDialogs`), and the server response is given by the test itself (`respond`).
 *
 * Mutation proof: remove `props.opened ? … : ignore` in `LazyConfirmModal` — Submit, Approve and
 * the wrappers test go red; in `LazyReasonModal` — Reject, Reopen, Recall and the wrappers test.
 */

vi.mock('@/shared/ui/ConfirmModal', async () => ({
  ConfirmModal: (await import('@/test/alwaysMountedDialogs')).ConfirmModal,
}));
vi.mock('@/shared/ui/ReasonModal', async () => ({
  ReasonModal: (await import('@/test/alwaysMountedDialogs')).ReasonModal,
}));

const CurrentUser = {
  denies: [],
  grants: { 'Project:7': 'Manage' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View', 'Document.Reopen'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'tester',
};

/** Write requests that reached the "server", in arrival order: `POST submit {…body…}`. */
const log: string[] = [];
/** Releases the response to the last write request; `null` — there was no request yet. */
let respond: (() => void) | null = null;

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (init?.method === 'POST') {
        const action = (url.split('?')[0] ?? '').split('/').at(-1) ?? '';
        log.push(`POST ${action} ${String(init.body)}`);
        // The server responds when the test says so.
        await new Promise<void>((resolve) => {
          respond = resolve;
        });

        return json({});
      }

      if (url.includes('/api/v1/me')) return json(CurrentUser);
      if (url.includes('/submission-target')) {
        return json({
          targetPeriodKey: 202601,
          nextPeriodKey: null,
          periods: [{ periodKey: 202601, state: 'Open', sheetStatus: 'Draft', submittable: true }],
          monthColumns: [],
        });
      }
      if (url.includes('/approver-edit?')) return json({ canApproverEdit: true });
      if (url.includes('/recall?')) return json({ canRecall: true });

      return json({});
    }),
  );
}

function show(state: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, 202601], {
    businessKey: 'DOC-1',
    createdAt: '2026-01-01T00:00:00Z',
    id: 1,
    nameL10n: null,
    projectId: 7,
    sheetCount: 1,
    sheetStates: {},
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions documentId={1} sheetDefId={2} periodKey={202601} state={state} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  log.length = 0;
  respond = null;
  vi.unstubAllGlobals();
});

interface Case {
  /** Sheet state in which the action is available. */
  readonly state: string;
  /** Action row button that opens the dialog. */
  readonly opener: string | RegExp;
  /** Confirm button in the dialog (a stub). */
  readonly confirm: string;
  /** The only request that should go. */
  readonly sent: string;
}

const Address = '"sheetDefId":2,"periodKey":202601';

const Cases: Readonly<Record<string, Case>> = {
  Submit: {
    state: 'Draft',
    opener: /workflow\.submitPeriod/,
    confirm: 'confirm:⟦document.submit⟧',
    sent: `POST submit {${Address},"acknowledgeWarnings":false}`,
  },
  Approve: {
    state: 'Submitted',
    opener: '⟦workflow.approvePeriod (period=January 2026)⟧',
    confirm: 'confirm:⟦workflow.approve⟧',
    sent: `POST approve {${Address},"approved":true,"reason":null}`,
  },
  Reject: {
    state: 'Submitted',
    opener: '⟦workflow.rejectPeriod (period=January 2026)⟧',
    confirm: 'reason:⟦workflow.reject⟧',
    sent: `POST approve {${Address},"approved":false,"reason":"${StubReason}"}`,
  },
  Reopen: {
    state: 'Submitted',
    opener: '⟦workflow.reopen⟧',
    confirm: 'reason:⟦workflow.reopen⟧',
    sent: `POST reopen {${Address},"reason":"${StubReason}"}`,
  },
  Recall: {
    state: 'Submitted',
    opener: '⟦workflow.recall⟧',
    confirm: 'reason:⟦workflow.recall⟧',
    sent: `POST recall {${Address},"reason":"${StubReason}"}`,
  },
};

describe('B145: підтвердження діалогу, що закривається, не виконує дію вдруге', () => {
  it.each(Object.keys(Cases))('%s: клік по кнопці діалогу після відповіді сервера не дає другого запиту', async (name) => {
    const { state, opener, confirm: confirmName, sent } = Cases[name] as Case;
    mockFetch();
    show(state);

    fireEvent.click(await screen.findByRole('button', { name: opener }));
    const confirm = await screen.findByRole('button', { name: confirmName });
    expect(confirm.getAttribute('data-opened')).toBe('true');

    fireEvent.click(confirm);
    await waitFor(() => {
      expect(log).toEqual([sent]);
    });

    // The server responded: the dialog is closed, the action finished (busy state cleared).
    respond?.();
    await waitFor(() => {
      expect(confirm.getAttribute('data-opened')).toBe('false');
      expect(confirm.getAttribute('data-pending')).toBe('false');
    });

    // A click on the button of the closing dialog (in a real `Modal` it is still in the DOM during the animation).
    fireEvent.click(confirm);

    // The same frame + tick that the action waits for before the request (`settleAndFlushEdits`): an unprotected request would have gone already.
    await settleAndFlushEdits();
    await settleAndFlushEdits();
    expect(log).toEqual([sent]);
    expect(confirm.getAttribute('data-pending')).toBe('false');
  });

  it('обгортки діалогів: відкритий підтверджує, закритий (ще в DOM) — ні', async () => {
    const confirmed = vi.fn();
    const reasoned = vi.fn();
    const dialogs = (opened: boolean): JSX.Element => (
      <>
        <LazyConfirmModal opened={opened} title="t" verb="go" onConfirm={confirmed} onClose={() => undefined} />
        <LazyReasonModal
          opened={opened}
          title="t"
          label="l"
          confirmLabel="go"
          onConfirm={reasoned}
          onClose={() => undefined}
        />
      </>
    );
    const view = render(dialogs(true));

    fireEvent.click(await screen.findByRole('button', { name: 'confirm:go' }));
    fireEvent.click(await screen.findByRole('button', { name: 'reason:go' }));
    expect(confirmed).toHaveBeenCalledTimes(1);
    expect(reasoned).toHaveBeenCalledTimes(1);
    expect(reasoned).toHaveBeenCalledWith(StubReason);

    // The dialog is closing: `opened = false`, the button is still in place.
    view.rerender(dialogs(false));
    fireEvent.click(screen.getByRole('button', { name: 'confirm:go' }));
    fireEvent.click(screen.getByRole('button', { name: 'reason:go' }));
    expect(confirmed).toHaveBeenCalledTimes(1);
    expect(reasoned).toHaveBeenCalledTimes(1);

    // Opened again — confirmation works again (the protection does not "stick").
    view.rerender(dialogs(true));
    fireEvent.click(screen.getByRole('button', { name: 'confirm:go' }));
    fireEvent.click(screen.getByRole('button', { name: 'reason:go' }));
    expect(confirmed).toHaveBeenCalledTimes(2);
    expect(reasoned).toHaveBeenCalledTimes(2);
  });
});
