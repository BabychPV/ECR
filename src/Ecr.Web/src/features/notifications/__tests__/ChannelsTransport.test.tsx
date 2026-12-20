import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ChannelsPanel } from '@/features/notifications/ChannelsPanel';
import { testTheme } from '@/test/render';

/**
 * The mail channel transport comes from the application settings (`c3652cee`), and whether the
 * channel has anything to deliver with (`208fb92e`, `transportConfigured`).
 *
 * ⛔ Four assertions this file exists for:
 *   1. the screen says WHERE the transport comes from, and says it by the server flag
 *      `transportFromConfiguration`, not by the channel kind;
 *   2. the "will not send" warning follows `transportConfigured === false`, AND
 *      NOT `transportFromConfiguration`: the server never returns
 *      `transportFromConfiguration: false` for mail, so a warning on that flag
 *      is dead (NEVER shown), and this is exactly what was fixed;
 *   3. the two flags are independent: a channel can at once take its transport from
 *      the application settings AND have it unconfigured (empty
 *      `Smtp:Host`); both lines are then on the screen together;
 *   4. saving does not carry `host`/`port`/`useTls`/`from`: the server would answer
 *      them with `422 ECR-REQ-0422`.
 */

/**
 * Catalogue strings the screen uses to talk about the transport. ⚠ Existing keys: a new one without
 * a row in `09-seed.sql` turns `EndpointCoverageTests` and the `a11y` gate red.
 */
const FromConfiguration = 'notifications.smtpTransportHint';
const NotConfigured = 'notifications.test.smtpNotConfigured';

interface Channel {
  readonly id: number;
  readonly name: string;
  readonly kind: 'Smtp' | 'TeamsWebhook';
  readonly isEnabled: boolean;
  readonly hasSecret: boolean;
  readonly modifiedAt: string;
  readonly settings: { readonly recipients?: string[]; readonly title?: string };
  readonly transportFromConfiguration: boolean;
  readonly transportConfigured: boolean;
}

const Mail: Channel = {
  id: 1,
  name: 'Ops mailbox',
  kind: 'Smtp',
  isEnabled: true,
  hasSecret: false,
  modifiedAt: '2026-09-01T10:00:00Z',
  settings: { recipients: ['ops@example.org'], title: 'ECR' },
  transportFromConfiguration: true,
  transportConfigured: true,
};

const Teams: Channel = {
  id: 2,
  name: 'Duty channel',
  kind: 'TeamsWebhook',
  isEnabled: true,
  hasSecret: true,
  modifiedAt: '2026-09-02T10:00:00Z',
  settings: { title: 'ECR' },
  transportFromConfiguration: false,
  transportConfigured: true,
};

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** Request bodies for writing a channel, in order of arrival. */
const sent: unknown[] = [];

function mockServer(channels: readonly Channel[]): void {
  sent.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = (init?.method ?? 'GET').toUpperCase();

      if (/\/api\/v1\/notifications\/channels(\/\d+)?$/.test(path) && method !== 'GET') {
        sent.push(JSON.parse(String(init?.body ?? 'null')));

        return json({ ...Mail, id: 99 });
      }

      if (path.endsWith('/api/v1/notifications/channels')) return json(channels);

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

describe('ChannelsPanel: транспорт пошти — з налаштувань застосунку', () => {
  it('поштовий канал з ознакою сервера — сказано, звідки транспорт; попередження немає', async () => {
    mockServer([Mail, Teams]);
    show();

    const row = await screen.findByRole('row', { name: /Ops mailbox/ });
    const text = row.textContent ?? '';

    expect(text).toContain(FromConfiguration);
    // ⚠ Mirror of the warning below: on the same line, but with `true`.
    expect(text).not.toContain(NotConfigured);
  }, 30_000);

  it('SMTP-транспорт процесу не налаштовано — попередження «не надсилатиме» поруч із підказкою', async () => {
    mockServer([{ ...Mail, transportConfigured: false }, Teams]);
    show();

    const row = await screen.findByRole('row', { name: /Ops mailbox/ });
    const text = row.textContent ?? '';

    /*
     * ⛔ The flag is read EXACTLY from `transportConfigured`, not from
     * `transportFromConfiguration` (which stays `true`) and not from
     * `kind === 'Smtp'`: replacing it with either would give "no
     * warning" here where the server said "nothing to deliver with".
     */
    expect(text).toContain(NotConfigured);
    // ⚠ An independent fact: the channel still takes its transport from the application
    // settings, it is just empty there. Both lines are on screen together.
    expect(text).toContain(FromConfiguration);
  }, 30_000);

  it('дзеркало: транспорт налаштовано — попередження немає навіть поруч із підказкою', async () => {
    mockServer([{ ...Mail, transportConfigured: true }, Teams]);
    show();

    const row = await screen.findByRole('row', { name: /Ops mailbox/ });
    const text = row.textContent ?? '';

    // ⛔ This and the previous test differ ONLY in `transportConfigured`:
    // the mutation "always show the warning" turns exactly this test red.
    expect(text).toContain(FromConfiguration);
    expect(text).not.toContain(NotConfigured);
  }, 30_000);

  it('Teams — ні «з налаштувань застосунку», ні попередження про SMTP', async () => {
    mockServer([Mail, Teams]);
    show();

    // ⚠ First wait for the mail row, otherwise "absent" is green before the data arrives.
    await screen.findByRole('row', { name: /Ops mailbox/ });
    const row = screen.getByRole('row', { name: /Duty channel/ });
    const text = row.textContent ?? '';

    expect(text).not.toContain(FromConfiguration);
    expect(text).not.toContain(NotConfigured);
  }, 30_000);

  it('форма наявного каналу каже те, що сказав сервер, а не статичну підказку', async () => {
    mockServer([{ ...Mail, transportConfigured: false }, Teams]);
    show();

    const row = await screen.findByRole('row', { name: /Ops mailbox/ });
    fireEvent.click(within(row).getByText(/notifications\.editChannel/));

    const dialog = await screen.findByRole('dialog');
    await within(dialog).findByLabelText(/notifications\.smtpRecipients/);

    // ⚠ The warning follows `transportConfigured` from the server response;
    // the hint "from application settings" stays (`transportFromConfiguration`
    // was not touched), and both lines on the form do not contradict each other.
    expect(dialog.textContent ?? '').toContain(NotConfigured);
    expect(dialog.textContent ?? '').toContain(FromConfiguration);
  }, 30_000);

  it('форма нового каналу — відповіді сервера ще немає, тож лишається підказка', async () => {
    mockServer([Mail, Teams]);
    show();

    fireEvent.click(await screen.findByText(/notifications\.addChannel/));

    const dialog = await screen.findByRole('dialog');
    await within(dialog).findByLabelText(/notifications\.smtpRecipients/);

    expect(dialog.textContent ?? '').toContain(FromConfiguration);
    expect(dialog.textContent ?? '').not.toContain(NotConfigured);
  }, 30_000);

  it('збереження не везе host/port/useTls/from — лише адресатів і префікс теми', async () => {
    mockServer([Mail, Teams]);
    show();

    const row = await screen.findByRole('row', { name: /Ops mailbox/ });
    fireEvent.click(within(row).getByText(/notifications\.editChannel/));

    const dialog = await screen.findByRole('dialog');
    await within(dialog).findByLabelText(/notifications\.smtpRecipients/);
    fireEvent.click(within(dialog).getByRole('button', { name: /common\.save/ }));

    await waitFor(() => expect(sent).toHaveLength(1), { timeout: 10_000 });

    const body = sent[0] as { settings?: Record<string, unknown> };

    // ⛔ The exact list of keys, not "no host": any of the four transport
    // fields gives `422 …notificationChannelTransportFromConfiguration`.
    expect(Object.keys(body.settings ?? {}).sort()).toEqual(['recipientRoleIds', 'recipients', 'title']);
    // ⚠ Recipient roles (D-263) are always sent: PUT replaces them wholesale, and without the field an edit would erase them.
    expect(body.settings).toEqual({ recipients: ['ops@example.org'], recipientRoleIds: [], title: 'ECR' });
  }, 30_000);
});
