import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ConsistencyIssuesPage } from '@/pages/admin/ConsistencyIssuesPage';
import { testTheme } from '@/test/render';

/**
 * The "check now" action on the consistency log.
 *
 * ⛔ Why it exists: a finding CANNOT be "acknowledged" (`Q15-03`) — it
 * disappears only when the next check passes. `POST /consistency/run`
 * existed, `runConsistencyCheck` existed, but the only consumer of the call was
 * its own test: what was fixed in the morning stayed in the list until the next night.
 *
 * ⚠ The string catalog is not loaded here, so `t()` yields `⟦key⟧` — labels
 * are found exactly that way.
 *
 * ⚠ The refusal code in stubs — only from `ErrorCodes.cs` (`ECR-AUTH-0403` =
 * `ErrorCodes.Forbidden`): an invented code breaks the guards in someone else's push.
 */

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

const JobId = 'IConsistencyCheckJob#42';

type JobReply = { status: number; body: unknown };

interface Scenario {
  permissions: string[];
  enqueue?: JobReply;
  /** Responses to `GET /jobs/{id}` in turn; the last one repeats. */
  job?: JobReply[];
}

interface Recorder {
  issuesCalls: () => number;
  sentBodies: string[];
  meAnswered: () => boolean;
  jobUrls: string[];
}

/*
 * ✎ W-3c: the list footer also carries `role="status"` (the "showing N" live region), so the run status row is found by
 * `data-outcome`, not by role.
 */
function runStatus(): HTMLElement | null {
  return document.querySelector<HTMLElement>('[data-outcome]');
}

async function findRunStatus(): Promise<HTMLElement> {
  return waitFor(() => {
    const node = runStatus();
    if (node === null) throw new Error('рядка стану прогону ще немає');
    return node;
  });
}

function problem(status: number, errorCode: string): unknown {
  return {
    type: 'about:blank',
    title: 'Forbidden',
    status,
    detail: 'Бракує права.',
    errorCode,
    correlationId: 'corr-1',
  };
}

/** A job that someone else (or the nightly schedule) queued before us. */
const RunningJobId = 'IConsistencyCheckJob#41';

/**
 * `409` "check already running" — in the form the server writes it.
 *
 * ⚠ Extensions lie FLAT at the top level of the body (RFC 9457 §3.2):
 * `ExceptionHandlingMiddleware` copies the handler's `Details`
 * (`RunConsistencyCheckHandler`: `jobId`, `state`, `messageKey`) into
 * `problem.Extensions`. `jobId === undefined` — the server did not name the job.
 */
function alreadyRunning(jobId: string | undefined): JobReply {
  return {
    status: 409,
    body: {
      type: 'https://ecr.example.com/errors/ECR-JOB-0409',
      title: 'Conflict',
      status: 409,
      detail: 'A consistency check is already in progress.',
      errorCode: 'ECR-JOB-0409',
      correlationId: 'corr-2',
      messageKey: 'err.ECR-JOB-0409.consistencyCheckRunning',
      state: 'Running',
      ...(jobId === undefined ? {} : { jobId }),
    },
  };
}

function jobState(state: string, error: string | null = null): JobReply {
  return { status: 200, body: { jobId: JobId, state, percent: 0, message: null, error } };
}

function mockApi(scenario: Scenario): Recorder {
  let issuesCalls = 0;
  let meAnswered = false;
  let jobCall = 0;
  let resolved = false;
  const sentBodies: string[] = [];
  const jobUrls: string[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';

      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
        });

      if (url.endsWith('/api/v1/me')) {
        meAnswered = true;

        return json({
          userId: 1,
          userName: 'admin',
          language: 'en',
          permissions: scenario.permissions,
          isSimulation: false,
          denies: [],
          grants: {},
          mustChangePassword: false,
          simulatedForUserId: null,
        });
      }

      if (url.includes('/api/v1/consistency/issues')) {
        issuesCalls += 1;

        // ⚠ After a successful run the finding is gone — exactly this is what the
        // administrator must see without reloading the page.
        return json({ items: resolved ? [] : [Finding], nextCursor: null, totalCount: null });
      }

      if (url.endsWith('/api/v1/consistency/run') && method === 'POST') {
        sentBodies.push(typeof init?.body === 'string' ? init.body : '');
        const reply = scenario.enqueue ?? { status: 202, body: { jobId: JobId } };

        return json(reply.body, reply.status);
      }

      if (url.includes('/api/v1/jobs/')) {
        jobUrls.push(url);
        const replies = scenario.job ?? [jobState('Succeeded')];
        const reply = replies[Math.min(jobCall, replies.length - 1)]!;
        jobCall += 1;

        if ((reply.body as { state?: string }).state === 'Succeeded') resolved = true;

        return json(reply.body, reply.status);
      }

      throw new Error(`Немає заглушки для ${method} ${url}`);
    }),
  );

  return { issuesCalls: () => issuesCalls, sentBodies, meAnswered: () => meAnswered, jobUrls };
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/admin/consistency']}>
        <QueryClientProvider client={client}>
          <ConsistencyIssuesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/** Presses "check now", enters a reason and confirms. */
async function runWithReason(reason: string): Promise<void> {
  fireEvent.click(await screen.findByRole('button', { name: RunNow }));

  const dialog = await screen.findByRole('dialog');

  fireEvent.change(within(dialog).getByRole('textbox'), { target: { value: reason } });
  fireEvent.click(within(dialog).getByRole('button', { name: RunNow }));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ConsistencyIssuesPage: «перевірити зараз»', () => {
  it('ставить перевірку з причиною, стежить за задачею і перечитує перелік на успіху', async () => {
    const api = mockApi({
      permissions: ['System.ViewHealth', 'System.RunJob'],
      job: [jobState('Running'), jobState('Succeeded')],
    });
    show();

    expect(await screen.findByText(Finding.message)).toBeTruthy();
    const before = api.issuesCalls();

    await runWithReason('Полагодили довідник');

    // The reason travels in the body — without it the server answers `422` on every press.
    await waitFor(() => expect(api.sentBodies).toHaveLength(1));
    expect(JSON.parse(api.sentBodies[0]!)).toEqual({ reason: 'Полагодили довідник' });

    // First — "running", as the server states it.
    const status = await findRunStatus();
    await waitFor(() => expect(status.getAttribute('data-outcome')).toBe('running'));
    expect(within(status).getByText('⟦consistency.runRunning⟧')).toBeTruthy();

    // `#` in the identifier is encoded: otherwise the path would be cut off by a fragment.
    expect(api.jobUrls[0]).toBe('/api/v1/jobs/IConsistencyCheckJob%2342');

    // Then the shared polling (`pollInterval`, 1.5 s) brings it to the final state.
    await waitFor(
      () => expect(runStatus()?.getAttribute('data-outcome')).toBe('succeeded'),
      { timeout: 5000 },
    );
    expect(screen.getByText('⟦consistency.runSucceeded⟧')).toBeTruthy();

    // ⛔ Main point: the list is RE-READ, and the fixed finding vanished from sight.
    await waitFor(() => expect(api.issuesCalls()).toBeGreaterThan(before));
    await waitFor(() => expect(screen.queryByText(Finding.message)).toBeNull());
    expect(await screen.findByText('⟦consistency.empty⟧')).toBeTruthy();
  }, 10000);

  it('збій задачі показано з текстом сервера, а не «успіх» і не вічне «виконується»', async () => {
    mockApi({
      permissions: ['System.ViewHealth', 'System.RunJob'],
      job: [jobState('Failed', 'Партиція 202601 недоступна.')],
    });
    show();

    await screen.findByText(Finding.message);
    await runWithReason('Полагодили довідник');

    const status = await findRunStatus();
    await waitFor(() => expect(status.getAttribute('data-outcome')).toBe('failed'));
    expect(within(status).getByText('⟦consistency.runFailed⟧')).toBeTruthy();
    expect(within(status).getByText('Партиція 202601 недоступна.')).toBeTruthy();

    // The finding stays: a failed run clears nothing.
    expect(screen.getByText(Finding.message)).toBeTruthy();
  });

  it('відмову постановки видно з кодом, і це не «порожньо» і не «виконується» (L10)', async () => {
    const api = mockApi({
      permissions: ['System.ViewHealth', 'System.RunJob'],
      enqueue: { status: 403, body: problem(403, 'ECR-AUTH-0403') },
    });
    show();

    await screen.findByText(Finding.message);
    await runWithReason('Полагодили довідник');

    const alert = await screen.findByRole('alert');
    expect(within(alert).getByText('ECR-AUTH-0403')).toBeTruthy();

    // There is no job — nothing to watch, and no status row either.
    expect(runStatus()).toBeNull();
    expect(api.jobUrls).toHaveLength(0);

    // The list is replaced neither by emptiness nor by a refusal.
    expect(screen.getByText(Finding.message)).toBeTruthy();
  });

  it('409 «вже йде» з jobId — не відмова: стежить за ТІЄЮ задачею і перечитує перелік на успіху', async () => {
    const api = mockApi({
      permissions: ['System.ViewHealth', 'System.RunJob'],
      enqueue: alreadyRunning(RunningJobId),
      job: [jobState('Running'), jobState('Succeeded')],
    });
    show();

    expect(await screen.findByText(Finding.message)).toBeTruthy();
    const before = api.issuesCalls();

    await runWithReason('Полагодили довідник');

    // State — "running", and the row explains why we are watching someone else's job.
    const status = await findRunStatus();
    await waitFor(() => expect(status.getAttribute('data-outcome')).toBe('running'));
    expect(within(status).getByText('⟦consistency.runJoined⟧')).toBeTruthy();

    // ⛔ We watch exactly the job from the `409` response, not nothing.
    expect(api.jobUrls[0]).toBe('/api/v1/jobs/IConsistencyCheckJob%2341');

    // And this is not a refusal: there is no red panel.
    expect(screen.queryByRole('alert')).toBeNull();

    await waitFor(
      () => expect(runStatus()?.getAttribute('data-outcome')).toBe('succeeded'),
      { timeout: 5000 },
    );

    // The list is re-read — the same as after our own job.
    await waitFor(() => expect(api.issuesCalls()).toBeGreaterThan(before));
    await waitFor(() => expect(screen.queryByText(Finding.message)).toBeNull());
    expect(screen.queryByRole('alert')).toBeNull();
  }, 10000);

  it('409 без jobId — відмова з кодом, стежити нема за чим', async () => {
    const api = mockApi({
      permissions: ['System.ViewHealth', 'System.RunJob'],
      enqueue: alreadyRunning(undefined),
    });
    show();

    await screen.findByText(Finding.message);
    await runWithReason('Полагодили довідник');

    const alert = await screen.findByRole('alert');
    expect(within(alert).getByText('ECR-JOB-0409')).toBeTruthy();

    expect(runStatus()).toBeNull();
    expect(screen.queryByText('⟦consistency.runJoined⟧')).toBeNull();
    expect(api.jobUrls).toHaveLength(0);
    expect(screen.getByText(Finding.message)).toBeTruthy();
  });

  it('«стан прочитати не вдалося» — окремий стан, а не «виконується»', async () => {
    const api = mockApi({
      permissions: ['System.RunJob'],
      job: [{ status: 403, body: problem(403, 'ECR-AUTH-0403') }],
    });
    show();

    await screen.findByText(Finding.message);
    await runWithReason('Полагодили довідник');

    const status = await findRunStatus();
    await waitFor(() => expect(status.getAttribute('data-outcome')).toBe('unknown'));
    expect(within(status).getByText('⟦consistency.runUnknown⟧')).toBeTruthy();
    expect(within(status).queryByText('⟦consistency.runRunning⟧')).toBeNull();

    // ⚠ The state is not read, hence no "success" either: the list was not re-read
    // as after completion, and the button is available again.
    expect(api.jobUrls).toHaveLength(1);

    // ⚠ `waitFor`: while the reason dialog is closing, the rest of the page is hidden
    // from the accessibility tree, and the button cannot be found by role.
    await waitFor(() =>
      expect(
        (screen.getByRole('button', { name: RunNow }) as HTMLButtonElement).disabled,
      ).toBe(false),
    );
  });

  describe('дзеркало права System.RunJob', () => {
    it('з правом — дія є', async () => {
      mockApi({ permissions: ['System.ViewHealth', 'System.RunJob'] });
      show();

      expect(await screen.findByRole('button', { name: RunNow })).toBeTruthy();
    });

    it('без права (лише System.ViewHealth, яким відкрито екран) — дії немає', async () => {
      const api = mockApi({ permissions: ['System.ViewHealth'] });
      show();

      await screen.findByText(Finding.message);
      await waitFor(() => expect(api.meAnswered()).toBe(true));

      // ⚠ The profile is received, and the list is rendered by the same render: the button,
      // if it were to appear, would already be here — see the neighboring case.
      await new Promise((resolve) => setTimeout(resolve, 50));
      expect(screen.queryByRole('button', { name: RunNow })).toBeNull();
    });
  });
});
