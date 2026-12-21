import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ChannelsPanel } from '@/features/notifications/ChannelsPanel';
import { testTheme } from '@/test/render';

/**
 * Notification channels (`BE-33`, the `/admin/notifications` screen).
 *
 * ⛔ Two assertions this file exists for:
 *   1. a refusal of `GET …/channels` does not look like "no channels set up"
 *      (directive D15 §0, rule L10) - otherwise the administrator creates a channel
 *      that already exists, and on the neighbouring panel the same refusal takes away the matrix axis
 *      of rules;
 *   2. a channel WITHOUT a secret is named by a warning, not an empty cell: it is
 *      enabled and will deliver nothing, and this is discovered exactly when
 *      notifications were needed.
 */

const Refusal = {
  type: 'about:blank',
  title: 'Internal Server Error',
  status: 500,
  detail: 'перелік каналів прочитати не вдалося',
  errorCode: 'ECR-SYS-0500',
  correlationId: 'cid-channels-1',
    // ⚠ Without the flag the detail does not reach the screen (language decision).
  messageKey: 'err.ECR-SYS-0500.unexpected',
};

const channels = [
  {
    id: 1,
    name: 'Ops mailbox',
    kind: 'Smtp',
    isEnabled: true,
    hasSecret: true,
    modifiedAt: '2026-09-01T10:00:00Z',
    settings: { recipients: ['ops@example.org'] },
    transportFromConfiguration: true,
  },
  {
    id: 2,
    name: 'Duty channel',
    kind: 'TeamsWebhook',
    isEnabled: true,
    hasSecret: false,
    modifiedAt: '2026-09-02T10:00:00Z',
    settings: { title: 'ECR' },
    transportFromConfiguration: false,
  },
];

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json',
    },
  });
}

function mockServer(result: 'ok' | 'refuse' | 'empty'): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      if (path.endsWith('/api/v1/notifications/channels')) {
        if (result === 'refuse') return json(Refusal, 500);

        return json(result === 'empty' ? [] : channels);
      }

      return json(null);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <ChannelsPanel />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

/**
 * U-3 (audit 2026-11): "Remove URL" erases the secret webhook URL, which the server does not return - irreversibly, so
 * via a confirmation with the channel name (like channel deletion, R-06/X-01).
 */
describe('ChannelsPanel: «Remove URL» вебхука', () => {
  it('U-3: Remove URL питає підтвердження і лише після нього шле secret: null', async () => {
    const secretCalls: { method: string; body: string | null }[] = [];
    const teams = { ...channels[1]!, id: 3, name: 'Teams duty', hasSecret: true };
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const path = String(input).split('?')[0] ?? '';
        if (path.endsWith('/api/v1/notifications/channels')) return json([teams]);
        if (path.endsWith('/api/v1/notifications/channels/3/secret')) {
          secretCalls.push({ method: String(init?.method ?? 'GET'), body: typeof init?.body === 'string' ? init.body : null });
          return json(teams);
        }
        return json(null);
      }),
    );
    show();

    const row = await screen.findByRole('row', { name: /Teams duty/ });
    fireEvent.click(within(row).getByText(/notifications\.setWebhook/));
    const secretDialog = await screen.findByRole('dialog', { name: /notifications\.setWebhook/ });
    fireEvent.click(within(secretDialog).getByRole('button', { name: /notifications\.clearWebhook/ }));

        // No request yet: first the confirmation dialog with the channel name.
    const confirm = await screen.findByRole('dialog', { name: /notifications\.clearWebhookTitle/ });
    expect(secretCalls).toEqual([]);

    fireEvent.click(within(confirm).getByRole('button', { name: /notifications\.clearWebhook/ }));
    await waitFor(() => {
      expect(secretCalls).toEqual([{ method: 'PUT', body: JSON.stringify({ secret: null }) }]);
    });
  }, 30_000);
});

describe('ChannelsPanel: відмова переліку ≠ «каналів не заведено»', () => {
  it('канали не приїхали — причина з кодом, таблиці НЕМАЄ', async () => {
    mockServer('refuse');
    show();

    const alert = await waitFor(() => screen.getByRole('alert'), { timeout: 10_000 });

    expect(alert.textContent ?? '').toContain('перелік каналів прочитати не вдалося');
    expect(alert.textContent ?? '').toContain('ECR-SYS-0500');
    expect(screen.queryByRole('table')).toBeNull();

    /*
          * ⚠ "Add channel" REMAINS available, and this is a decision, not an oversight:
          * creating a channel while the list is unread is legitimate, and a ban would take away
          * work without preventing data corruption (a duplicate gets deleted). Exactly
          * what corrupts data is forbidden - as in the period archiving guard.
     */
    expect(screen.getByText(/notifications\.addChannel/)).toBeDefined();
  }, 30_000);

  it('канали приїхали — таблиця на місці, банера немає', async () => {
    mockServer('ok');
    show();

        // ⚠ Mirror: first wait for the data itself - otherwise "no banner" is green
        // on any code.
    await screen.findByText('Ops mailbox');

    expect(screen.queryByRole('alert')).toBeNull();
  }, 30_000);

  it('канал Teams без адреси вебхука названий попередженням, а не порожньою коміркою', async () => {
    mockServer('ok');
    show();

    const row = await screen.findByRole('row', { name: /Duty channel/ });

        // ⛔ Specifically in the row of a channel without an address - a search across the whole screen would stay
        // green if the warning were placed elsewhere.
    expect(row.textContent ?? '').toContain('notifications.webhookMissing');
  }, 30_000);

  it('для поштового каналу секрет — «не застосовується», а не «немає секрету»', async () => {
    mockServer('ok');
    show();

    const row = await screen.findByRole('row', { name: /Ops mailbox/ });

    /*
          * ⛔ Verified in the server code, not by contract names: the channel secret
          * is read only by `TeamsWebhookSender` (for it this is the webhook URL), while
          * `SmtpChannelSender` takes the password from the process transport. So "no
          * secret" for mail would read as an unfinished setup - and
          * the administrator would look for a password this channel will never ask for.
     */
    expect(row.textContent ?? '').toContain('notifications.notApplicable');
    expect(row.textContent ?? '').not.toContain('notifications.webhookMissing');

        // ⚠ Why "not applicable" is the description of the badge itself, and it is in the
        // tab order: the `title` that explained this earlier is not visible from the keyboard.
    const notApplicable = within(row).getByText(/notifications\.notApplicable/);
    expect(notApplicable.hasAttribute('title')).toBe(false);
    expect(notApplicable.tabIndex).toBe(0);
    expect(
      within(row).queryAllByRole('paragraph', { description: /notifications\.secretNotUsedSmtp/ }),
    ).toContain(notApplicable);

        // ⚠ And there is no action either: a stored address for mail will go nowhere.
    expect(within(row).queryByText(/notifications\.setWebhook/)).toBeNull();
  }, 30_000);

  it('форма поштового каналу не показує полів, яких сервер не читає', async () => {
    mockServer('ok');
    show();

    fireEvent.click(await screen.findByText(/notifications\.addChannel/));

        // ⚠ First wait for the form itself - otherwise the assertion about the absence of
        // fields is green simply because the modal has not opened yet.
    await screen.findByLabelText(/notifications\.smtpRecipients/);

    /*
          * ⛔ The `host`/`port`/`from`/`useTls` fields are neither in the form nor in the contract
          * (decision 2026-09-20): the transport is taken from the application settings, and
          * an attempt to save them is `422`. If shown, they would promise a setting that
          * will not happen.
     */
    expect(screen.queryByLabelText(/notifications\.smtpHost/)).toBeNull();
    expect(screen.queryByLabelText(/notifications\.smtpPort/)).toBeNull();
    expect(screen.queryByLabelText(/notifications\.smtpFrom/)).toBeNull();
    expect(screen.queryByLabelText(/notifications\.smtpUseTls/)).toBeNull();
  }, 30_000);

  it('каналів справді немає — пояснення, а не порожня таблиця', async () => {
    mockServer('empty');
    show();

    /*
          * ⚠ The catalog is not loaded in the test, so `t()` returns the marked key
          * `⟦notifications.noChannels⟧`. The closing bracket in the template is required:
          * without it the same expression would match `noChannelsHint` too, and the case
          * would pass even if only the hint remained without the heading.
     */
    await screen.findByText(/notifications\.noChannels⟧/);

    expect(screen.queryByRole('table')).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  }, 30_000);
});
