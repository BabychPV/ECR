import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { RulesMatrixPanel } from '@/features/notifications/RulesMatrixPanel';
import type { NotificationChannel, NotificationRuleMatrix } from '@/features/notifications/api';
import { testTheme } from '@/test/render';

/**
 * Directive №15 §0, rule `L10`: **"no rights" ≠ "empty" ≠ "nothing
 * set up"** — on the notification rules matrix (`BE-33b`).
 *
 * ⛔ Why the cost is highest here. `PUT /notifications/rules` replaces the matrix
 * WHOLESALE: a cell that is not in the body disappears. So a panel that drew the
 * table from an UNKNOWN state (the rules request failed, the channels did not, or vice versa)
 * would give the user a button that saves an empty matrix over the existing rules
 * — i.e. silently turns off all system notifications. The consequence would be seen not at once, but
 * when a task fails and nobody finds out about it.
 *
 * ⚠ The five cases below are proof at assembly, and three of them exist precisely so that
 * this could not be "fixed" with a banner everywhere and always:
 *   A, B — each of the two failures separately (they have DIFFERENT codes, and the banner is looked up
 *          by code, because there may be more than one `role="alert"` in the tree);
 *   C    — the mirror: both responses are in place, the matrix is drawn, there is no banner,
 *          the button is available;
 *   D    — zero channels with a SUCCESSFUL response: this is a third state, not a failure;
 *   E    — the edit reaches the `PUT` body exactly as it is on screen.
 */

/** Channels — the matrix axis. */
const Channels: NotificationChannel[] = [
  {
    id: 7,
    name: 'Пошта чергового',
    kind: 'Smtp',
    isEnabled: true,
    hasSecret: true,
    modifiedAt: '2026-09-01T10:00:00Z',
    settings: { recipients: ['ops@corp.example'] },
    transportFromConfiguration: true,
    transportConfigured: true,
  },
  {
    id: 9,
    name: 'Teams: черговий',
    kind: 'TeamsWebhook',
    isEnabled: true,
    hasSecret: true,
    modifiedAt: '2026-09-01T10:00:00Z',
    settings: { title: 'ECR' },
    transportFromConfiguration: false,
    transportConfigured: true,
  },
];

/**
 * Server matrix.
 *
 * ⚠ `eventKinds` — ALL five event kinds, and `rules` — one filled cell.
 * That is how the contract is described: a cell without a rule is empty, not absent.
 */
const Matrix: NotificationRuleMatrix = {
  eventKinds: [
    'JobFailed',
    'ConsistencyIssuesFound',
    'PartitionsRunningOut',
    'CollectionFailed',
    'ExportFailed',
  ],
  rules: [{ channelId: 7, eventKind: 'JobFailed', isEnabled: true, minSeverity: 'Warning' }],
};

/**
 * Rules read failure.
 *
 * ⚠ `messageKey` is mandatory: without it `ErrorAlert` does NOT show the detail
 * at all (`problemText.mayShowDetail` — a raw server sentence is not marked as
 * assembled from the catalog), and the test would check the title alone.
 */
const RulesFailure = {
  title: 'Internal error',
  status: 500,
  detail: 'матрицю правил прочитати не вдалося',
  errorCode: 'ECR-SYS-0500',
  correlationId: 'corr-rules-1',
  messageKey: 'err.ECR-SYS-0500.contactAdmin',
};

/** Channels read failure — "no rights", a different code and a different correlation. */
const ChannelsFailure = {
  title: 'Access denied',
  status: 403,
  detail: 'потрібне право NotificationsManage',
  errorCode: 'ECR-ACCS-0403',
  correlationId: 'corr-channels-1',
  messageKey: 'err.ECR-ACCS-0403.permission',
};

/** What answers the panel's two requests. */
interface Plan {
  readonly rules: 'ok' | 'fail';
  readonly channels: 'ok' | 'fail' | 'empty';
}

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** Body of `PUT /notifications/rules` as the client composed it. */
interface SavedBody {
  rules: NotificationRuleMatrix['rules'];
}

/**
 * Server stub.
 *
 * ⚠ `fetch` itself is replaced, not the `api.ts` module: the proof must pass through the
 * real `apiFetch` — otherwise the failure would not become an `EcrApiError`, and the code with
 * correlation on screen would come from the test, not from the product.
 *
 * ⚠ The path is compared WITHOUT the query string and for an exact match.
 */
function mockServer(plan: Plan): SavedBody[] {
  const saved: SavedBody[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = init?.method ?? 'GET';

      if (path === '/api/v1/notifications/rules' && method === 'PUT') {
        const body = JSON.parse(String(init?.body)) as SavedBody;
        saved.push(body);

        // ⚠ The server answers with the WHOLE matrix — which is what the panel puts into the cache.
        return jsonResponse({ eventKinds: Matrix.eventKinds, rules: body.rules });
      }

      if (path === '/api/v1/notifications/rules') {
        return plan.rules === 'fail' ? jsonResponse(RulesFailure, 500) : jsonResponse(Matrix);
      }

      if (path === '/api/v1/notifications/channels') {
        if (plan.channels === 'fail') return jsonResponse(ChannelsFailure, 403);

        return jsonResponse(plan.channels === 'empty' ? [] : Channels);
      }

      throw new Error(`Непередбачена адреса: ${method} ${path}`);
    }),
  );

  return saved;
}

/** Renders the panel and returns the query client — it shows when a response has arrived. */
function show(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <RulesMatrixPanel />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

/**
 * Wait ceiling.
 *
 * ⛔ Ten seconds, not 400,000 ms "like the neighbours": waiting for a condition that will NOT
 * occur — which is exactly what RED of this test looks like — hangs for exactly its limit, and the
 * message "Unable to find …" is more useful than "Test timed out".
 */
const SettleTimeout = 10_000;
const TestTimeout = 30_000;

/** Waits until BOTH requests have responded: until then the mirror assertions are empty. */
async function awaitSettled(
  client: QueryClient,
  rules: 'error' | 'success',
  channels: 'error' | 'success',
): Promise<void> {
  await waitFor(
    () => {
      expect(client.getQueryState(['notifications', 'rules'])?.status).toBe(rules);
      expect(client.getQueryState(['notifications', 'channels'])?.status).toBe(channels);
    },
    { timeout: SettleTimeout },
  );
}

/**
 * Failure banner — looked up by CODE, not by role.
 *
 * ⛔ There may be more than one `role="alert"` in the tree (Mantine's `Alert` draws it even where
 * there is no failure), so "there is a banner" is checked by what exists only in the banner.
 */
async function alertWithCode(code: string): Promise<HTMLElement> {
  return waitFor(
    () => {
      const found = screen
        .getAllByRole('alert')
        .find((node) => (node.textContent ?? '').includes(code));

      expect(found).toBeTruthy();

      return found as HTMLElement;
    },
    { timeout: SettleTimeout },
  );
}

/** Flag of the "event × channel" cell. */
function cellBox(eventKind: string, channelName: string): HTMLElement {
  return screen.getByRole('checkbox', {
    name: `⟦notifications.event.${eventKind}⟧ · ${channelName}`,
  });
}

/**
 * Severity threshold field of the same cell.
 *
 * ⚠ By LABEL, not by role: there are ten fields in the matrix, and the role is shared by them.
 */
function severityField(eventKind: string, channelName: string): HTMLElement {
  return screen.getByLabelText(
    `⟦notifications.minSeverity⟧ · ⟦notifications.event.${eventKind}⟧ · ${channelName}`,
  );
}

function saveButton(): HTMLElement | null {
  return screen.queryByRole('button', { name: '⟦notifications.saveRules⟧' });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('RulesMatrixPanel: відмова ≠ порожня матриця (L10)', () => {
  it(
    'А. GET /notifications/rules відмовляє — причина з кодом на екрані, матриці немає, зберегти не можна',
    async () => {
      mockServer({ rules: 'fail', channels: 'ok' });
      show();

      const alert = await alertWithCode('ECR-SYS-0500');

      expect(alert.textContent ?? '').toContain(RulesFailure.detail);
      expect(alert.textContent ?? '').toContain('corr-rules-1');

      // ⛔ There are no dead-end screens (`FR-14.24`).
      expect(within(alert).getByRole('button', { name: '⟦common.retry⟧' })).toBeTruthy();

      // ⛔ The main assertion: there is NO matrix, and no button that would save an empty
      // matrix over the existing rules either.
      expect(screen.queryByRole('table')).toBeNull();
      expect(saveButton()).toBeNull();
    },
    TestTimeout,
  );

  it(
    'Б. GET /notifications/channels відмовляє — те саме, і код у банері ІНШИЙ',
    async () => {
      mockServer({ rules: 'ok', channels: 'fail' });
      show();

      const alert = await alertWithCode('ECR-ACCS-0403');

      expect(alert.textContent ?? '').toContain(ChannelsFailure.detail);
      expect(alert.textContent ?? '').toContain('corr-channels-1');

      // ⚠ The rules were read successfully in this case — and that is NOT a reason to draw
      // the matrix: without channels it has no axis, i.e. saving would wipe everything.
      expect(screen.queryByRole('table')).toBeNull();
      expect(saveButton()).toBeNull();
    },
    TestTimeout,
  );

  it(
    'В. ДЗЕРКАЛО: обидві відповіді на місці — матриця з УСІХ подій, банера немає, кнопка є',
    async () => {
      mockServer({ rules: 'ok', channels: 'ok' });
      const client = show();

      // First — that the responses REALLY arrived: otherwise "no banner" is green
      // simply because there is nothing to draw yet.
      await awaitSettled(client, 'success', 'success');

      expect(screen.getByRole('table')).toBeTruthy();

      // ⛔ There is a row for EVERY server event kind, not only those where a rule is already
      // set up: otherwise there is no way to create the first rule for an event.
      for (const eventKind of Matrix.eventKinds) {
        expect(cellBox(eventKind, 'Пошта чергового')).toBeTruthy();
        expect(cellBox(eventKind, 'Teams: черговий')).toBeTruthy();
      }

      // The filled cell arrived enabled, the empty one did not.
      expect((cellBox('JobFailed', 'Пошта чергового') as HTMLInputElement).checked).toBe(true);
      expect((cellBox('JobFailed', 'Teams: черговий') as HTMLInputElement).checked).toBe(false);

      // ⚠ The button is there, but disabled until the first edit (U14a): there is nothing to save.
      expect(saveButton()).toBeTruthy();
      expect((saveButton() as HTMLButtonElement).disabled).toBe(true);
      expect(screen.queryByRole('button', { name: '⟦common.retry⟧' })).toBeNull();
      expect(screen.queryByText(/ECR-SYS-0500|ECR-ACCS-0403/)).toBeNull();
    },
    TestTimeout,
  );

  it(
    'Г. Каналів нуль УСПІШНОЮ відповіддю — пояснення, а не «матриця без колонок»',
    async () => {
      mockServer({ rules: 'ok', channels: 'empty' });
      const client = show();

      await awaitSettled(client, 'success', 'success');

      // ⚠ The panel's own key — `notifications.rulesNoChannels`/`…Hint`, NOT
      // `notifications.noChannels`/`…Hint` from `ChannelsPanel`: see the comment
      // above this block in `RulesMatrixPanel.tsx`.
      expect(screen.getByText('⟦notifications.rulesNoChannels⟧')).toBeTruthy();
      expect(screen.getByText('⟦notifications.rulesNoChannelsHint⟧')).toBeTruthy();

      // ⛔ This is NOT a failure: no banner and no "retry" action.
      expect(screen.queryByRole('table')).toBeNull();
      expect(screen.queryByRole('button', { name: '⟦common.retry⟧' })).toBeNull();
    },
    TestTimeout,
  );

  it(
    'Д. Збереження шле в тілі PUT рівно те, що на екрані — і вимкнена клітинка з нього ЗНИКАЄ',
    async () => {
      const saved = mockServer({ rules: 'ok', channels: 'ok' });
      const client = show();

      await awaitSettled(client, 'success', 'success');

      // Remove the rule that came from the server…
      fireEvent.click(cellBox('JobFailed', 'Пошта чергового'));

      // …and create a new one on another channel.
      fireEvent.click(cellBox('JobFailed', 'Teams: черговий'));

      // The severity threshold — from the set, by catalog labels, not by server codes.
      fireEvent.click(severityField('JobFailed', 'Teams: черговий'));
      fireEvent.click(await screen.findByRole('option', { name: '⟦status.severity.Error⟧' }));

      fireEvent.click(saveButton() as HTMLElement);

      await waitFor(() => expect(saved).toHaveLength(1), { timeout: SettleTimeout });

      /*
       * ⛔ The BODY is checked, not the fact of the call: "saved" and "saved what
       * the user saw" are different assertions, and the second is the only one worth attention here.
       *
       * ⚠ A removed cell is ABSENT from the body (not `isEnabled: false`): the server
       * replaces the matrix wholesale, so absence is precisely "the rule does not apply".
       */
      expect(saved[0]).toEqual({
        rules: [{ channelId: 9, eventKind: 'JobFailed', isEnabled: true, minSeverity: 'Error' }],
      });
    },
    TestTimeout,
  );
});
