import { confirmSubmit } from '@/test/confirmSubmit';
import { isValidElement, type ReactElement } from 'react';
import { NothingChangedSinceSubmission, changesAreRead } from '@/test/approveDialog';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { DocumentLock } from '@/features/documents/documentLock';
import { SheetActions } from '../SheetActions';

/**
 * Sheet actions, the fourth round of live verification:
 *
 *  - `F-17` — an operator with a Write grant did not see "Submit" and did not know why;
 *  - `F-18` — in a closed period and an archived project "Submit" and
 *    "Recalculate" were active although the server refused;
 *  - `X-05` — "Approve" in `color="green"` had a contrast of 2.4:1;
 *  - `X-25` — "Approve" fired without confirmation;
 *  - `X-04` — a recalculation failure showed the raw server text (in Ukrainian,
 *    the SQL exception text), not the reason from the catalogue.
 */

const SlowEnvTimeout = 400_000;

const DocumentId = 1;
const SheetDefId = 42;
const PeriodKey = 202601;
const ProjectId = 7;

vi.mock('@mantine/notifications', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@mantine/notifications')>();

  return { ...actual, notifications: { ...actual.notifications, show: vi.fn() } };
});

const posts: { url: string; body: unknown }[] = [];

function mockFetch(options: { grants: Record<string, string>; jobState?: string; submitDenied?: boolean }): void {
  posts.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      // ✎ PB2-P2-2: Approve/Reject on a submitted sheet — by the server's answer; here the approver has an Approve grant.
      if (url.includes('/changes-since-submission')) return json(NothingChangedSinceSubmission);
      if (url.includes('/approver-edit')) return json({ canApproverEdit: options.grants['Project:7'] === 'Approve' });

      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: options.grants,
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: ['Document.View'],
          simulatedForUserId: null,
          userId: 9,
          userName: 'tester',
        });
      }

      if (init?.method === 'POST') {
        posts.push({ url, body: JSON.parse(String(init.body ?? 'null')) as unknown });

        // D-285: Write without the project right Document.Submit — the decision is the server's.
        if (options.submitDenied === true && url.includes('/submit')) {
          return json(
            {
              status: 403,
              title: 'Forbidden',
              errorCode: 'ECR-ACCS-0403',
              messageKey: 'err.ECR-ACCS-0403.submitDenied',
              reason: 'InsufficientGrantLevel',
              reasonKey: 'deny.InsufficientGrantLevel.Submit',
              sheetDefId: String(SheetDefId),
            },
            403,
          );
        }

        return url.includes('/recalculate') ? json({ jobId: 'job-1' }, 202) : json({});
      }

      if (url.includes('/api/v1/jobs/')) {
        return json({
          jobId: 'job-1',
          state: options.jobState ?? 'Running',
          percent: 100,
          message: null,
          // ⛔ Exactly what the operator saw: a server sentence in Ukrainian.
          error: 'Не вдалося перерахувати: помилка SQL 547 (FK_CalculationResult_Row).',
          errorCode: 'ECR-CALC-4221',
          correlationId: 'corr-77',
        });
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function show(options: {
  grants: Record<string, string>;
  state: string;
  lock?: DocumentLock | null;
  jobState?: string;
  submitDenied?: boolean;
}): void {
  mockFetch(options);

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', DocumentId, PeriodKey], {
    businessKey: 'DOC-1',
    createdAt: '2026-01-01T00:00:00Z',
    id: DocumentId,
    nameL10n: null,
    projectId: ProjectId,
    sheetCount: 1,
    sheetStates: { S1: options.state },
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions
          documentId={DocumentId}
          sheetDefId={SheetDefId}
          periodKey={PeriodKey}
          state={options.state}
          lock={options.lock ?? null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.mocked(notifications.show).mockClear();
});

// ✎ D-285 (coordinator decision): F-17 (disabled "Submit" for Write) removed.
// /me does not return the project rights of scoped roles, so the client cannot know about
// `Document.Submit`; the button is active for Write, and the refusal is given by the SERVER (403).
describe('D-285: «Submit» при гранті Write — активна, відмову пояснює сервер', () => {
  it(
    'кнопка активна й без Document.Submit у /me; на 403 submitDenied показується помилка',
    async () => {
      show({ grants: { 'Project:7': 'Write' }, state: 'Draft', submitDenied: true });

      const submit = await screen.findByRole('button', { name: /workflow\.submitPeriod/ }, { timeout: SlowEnvTimeout });

      expect(submit.getAttribute('aria-disabled')).not.toBe('true');
      expect(screen.queryByTestId('submit-needs-grant')).toBeNull();

      fireEvent.click(submit);
      await confirmSubmit();

      await waitFor(() => expect(posts.some((p) => p.url.includes('/submit'))).toBe(true));
      await waitFor(() => expect(notifications.show).toHaveBeenCalled());
      expect(vi.mocked(notifications.show).mock.calls[0]?.[0]).toMatchObject({ color: 'statusError' });
    },
    SlowEnvTimeout,
  );

  it(
    'грант Submit — звичайна кнопка, без пояснення',
    async () => {
      show({ grants: { 'Project:7': 'Submit' }, state: 'Draft' });

      await screen.findByRole('button', { name: /workflow\.submitPeriod/ }, { timeout: SlowEnvTimeout });
      expect(screen.queryByTestId('submit-needs-grant')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'грант Read — подавати не збирався: ні кнопки, ні пояснення',
    async () => {
      show({ grants: { 'Project:7': 'Read' }, state: 'Draft' });

      await screen.findByRole('button', { name: /workflow\.recalculate/ }, { timeout: SlowEnvTimeout });
      expect(screen.queryByTestId('submit-needs-grant')).toBeNull();
      expect(screen.queryByRole('button', { name: /workflow\.submitPeriod/ })).toBeNull();
    },
    SlowEnvTimeout,
  );
});

describe('F-18: закритий період і архівний проєкт — жодної дії, яку сервер відхилить', () => {
  it.each<DocumentLock>(['periodClosed', 'periodNotOpen', 'projectArchived'])(
    '%s — ні «Submit», ні «Recalculate»',
    async (lock) => {
      show({ grants: { 'Project:7': 'Manage' }, state: 'Draft', lock });

      // ⚠ The profile arrived — otherwise the absence of buttons would prove nothing.
      await waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalled());
      await new Promise((resolve) => setTimeout(resolve, 200));

      expect(screen.queryByRole('button', { name: /workflow\.submitPeriod/ })).toBeNull();
      expect(screen.queryByRole('button', { name: /workflow\.recalculate/ })).toBeNull();
      expect(screen.queryByTestId('submit-needs-grant')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'без причини ті самі кнопки на місці (дзеркало)',
    async () => {
      show({ grants: { 'Project:7': 'Manage' }, state: 'Draft', lock: null });

      expect(await screen.findByRole('button', { name: /workflow\.submitPeriod/ }, { timeout: SlowEnvTimeout })).toBeTruthy();
      expect(screen.getByRole('button', { name: /workflow\.recalculate/ })).toBeTruthy();
    },
    SlowEnvTimeout,
  );
});

describe('X-05, X-25: «Approve» — контрастний токен і підтвердження', () => {
  it(
    'клік не затверджує одразу — спершу діалог; затверджує лише підтвердження',
    async () => {
      show({ grants: { 'Project:7': 'Approve' }, state: 'Submitted' });

      const approve = await screen.findByRole('button', { name: /workflow\.approve/ }, { timeout: SlowEnvTimeout });

      // ⛔ `X-05`: not `green` (2.4:1), but `statusSuccess` — a theme token that
      // holds AA 4.5:1 (`contrast.test.ts`).
      expect(approve.getAttribute('style') ?? '').toContain('statusSuccess');
      expect(approve.getAttribute('style') ?? '').not.toContain('--mantine-color-green');

      fireEvent.click(approve);
      expect(posts).toHaveLength(0);

      const dialog = await changesAreRead(await screen.findByRole('dialog'));
      expect(dialog.textContent).toContain('workflow.approveHint');

      const confirm = [...dialog.querySelectorAll('button')].find((button) =>
        (button.textContent ?? '').includes('workflow.approve'),
      );
      if (confirm === undefined) throw new Error('немає кнопки підтвердження');
      fireEvent.click(confirm);

      await waitFor(() => expect(posts).toHaveLength(1));
      expect(posts[0]?.url).toContain('/approve');
      expect(posts[0]?.body).toMatchObject({ approved: true, sheetDefId: SheetDefId, periodKey: PeriodKey });
    },
    SlowEnvTimeout,
  );
});

describe('X-04: провал перерахунку — причина з каталогу, а не сирий текст сервера', () => {
  it(
    'тост несе код через каталог і кореляцію, а не речення сервера',
    async () => {
      show({ grants: { 'Project:7': 'Manage' }, state: 'Draft', jobState: 'Failed' });

      fireEvent.click(await screen.findByRole('button', { name: /workflow\.recalculate/ }, { timeout: SlowEnvTimeout }));

      await waitFor(() =>
        expect(vi.mocked(notifications.show).mock.calls.some(([options]) => options.color === 'statusError')).toBe(true),
      );

      const call = vi.mocked(notifications.show).mock.calls.find(([options]) => options.color === 'statusError');
      const message = call?.[0].message;

      expect(typeof message).not.toBe('string');
      expect(isValidElement(message)).toBe(true);

      const props = (message as ReactElement<{ errorCode?: string; correlationId?: string; state?: string }>).props;
      expect(props.errorCode).toBe('ECR-CALC-4221');
      expect(props.correlationId).toBe('corr-77');
      expect(JSON.stringify(call?.[0])).not.toContain('помилка SQL');
    },
    SlowEnvTimeout,
  );
});
