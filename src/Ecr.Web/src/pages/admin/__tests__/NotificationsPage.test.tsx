import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { NotificationsPage } from '@/pages/admin/NotificationsPage';
import type { NotificationChannel, NotificationRuleMatrix } from '@/features/notifications/api';
import { renderWithQuery } from '@/test/render';

/**
 * `/admin/notifications`: the heading between `ChannelsPanel` and `RulesMatrixPanel`,
 * and each block's own text on an empty stand.
 *
 * ⛔ Two defects this file catches.
 *
 * 1. (closed by the heading between the blocks) Without a heading between the blocks two different
 *    facts — "no channels" (`ChannelsPanel`) and "no rules because there are no
 *    channels" (`RulesMatrixPanel`) — would look like one block printed
 *    twice.
 * 2. (closed by a separate catalog key) `RulesMatrixPanel` took someone else's text
 *    `notifications.noChannels` / `notifications.noChannelsHint` — the same one
 *    as `ChannelsPanel` above it — instead of its own
 *    `notifications.rulesNoChannels` / `notifications.rulesNoChannelsHint`.
 *    Even with a heading between the blocks this read as copy-paste: under the label
 *    "Rules" stood the text "No channels yet".
 *
 * ⚠ `RulesMatrixPanel` deliberately does NOT draw its own heading (the comment above
 * the table `aria-label` in `RulesMatrixPanel.tsx`: a separate `<Title>` inside the
 * block would break `heading-order`, the gates `a11y (dark)`/`a11y (light)`) — "the level
 * is set by the page". So the heading is in `NotificationsPage.tsx`, and the block's own
 * text is in `RulesMatrixPanel.tsx` (catalog keys, `09-seed.sql`).
 *
 * The proof of defect (1) is built on the order of nodes in the DOM, not only on
 * the presence of a heading: a mutation that adds a heading anywhere (for example,
 * under both blocks or before both) should leave this test red.
 * The proof of defect (2) is on DIFFERENT keys under two headings: the test does not mock
 * the `ui-strings` catalog, so `t()` returns the marked key (`⟦key⟧`), and
 * a mutation that returns `RulesMatrixPanel` to `notifications.noChannels`
 * will make both blocks identical again — the test goes red.
 */

const Matrix: NotificationRuleMatrix = {
  eventKinds: ['JobFailed'],
  rules: [],
};

/** SMTP settings (D-263): a lazily loaded panel above the channels; without a response it draws an alert. */
const Smtp = {
  host: '',
  port: 587,
  encryptionMode: 'StartTls',
  fromAddress: '',
  fromName: null,
  authMode: 'None',
  userName: null,
  hasPassword: false,
  isEnabled: false,
  source: 'none',
  configured: false,
  updatedAt: null,
};

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** Empty stand: zero channels, zero rules, zero deliveries — all three responses succeed. */
function mockEmptyStand(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      if (path === '/api/v1/notifications/channels') return json([]);
      if (path === '/api/v1/notifications/smtp') return json(Smtp);
      if (path === '/api/v1/notifications/rules') return json(Matrix);
      if (path === '/api/v1/notifications/deliveries') {
        return json({ items: [], nextCursor: null, totalCount: 0 });
      }

      throw new Error(`Непередбачена адреса: ${path}`);
    }),
  );
}

function show(): void {
  renderWithQuery(<NotificationsPage />);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('NotificationsPage: заголовок розділяє тексти ChannelsPanel і RulesMatrixPanel, і тексти різні', () => {
  it('порожній стенд — блок Rules показує ВЛАСНИЙ текст, не текст блоку Channels', async () => {
    mockEmptyStand();
    show();

    // ⛔ Main assertion against defect (2): the keys under the headings are DIFFERENT.
    // Before the fix the same `⟦notifications.noChannels⟧` would stand twice here.
    const channelsBlock = await waitFor(
      () => screen.getByText('⟦notifications.noChannels⟧'),
      { timeout: 10_000 },
    );
    const rulesBlock = screen.getByText('⟦notifications.rulesNoChannels⟧');

    expect(screen.getByText('⟦notifications.noChannelsHint⟧')).toBeDefined();
    expect(screen.getByText('⟦notifications.rulesNoChannelsHint⟧')).toBeDefined();

    // The rules section heading is from the catalog key `notifications.rules`
    // (value `Rules` in `09-seed.sql`), level `<h2>`, as in `ChannelsPanel`.
    const rulesHeading = screen.getByRole('heading', { name: '⟦notifications.rules⟧' });
    expect(rulesHeading.tagName).toBe('H2');

    // ⛔ Proof of defect (1): the heading stands STRICTLY between the Channels block and
    // the Rules block, and not elsewhere on the page (before both or after both).
    expect(
      channelsBlock.compareDocumentPosition(rulesHeading) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
    expect(
      rulesHeading.compareDocumentPosition(rulesBlock) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
  });

  it('порядок заголовків сторінки: h3 «Notifications» → h2 «SMTP» → h2 «Channels» → h2 «Rules» → h2 «Templates»', async () => {
    mockEmptyStand();
    show();

    // ⚠ The SMTP panel is a lazy chunk (D-263): without waiting for its heading the list would depend on whether
    // the chunk managed to load — i.e. it would be flaky.
    await screen.findByRole('heading', { name: '⟦smtp.title⟧' }, { timeout: 10_000 });
    // ⚠ Notification templates (CL-6) are also a lazy chunk, after the rules: recipients are derived from the matrix.
    await screen.findByRole('heading', { name: '⟦notificationTemplates.title⟧' }, { timeout: 10_000 });
    await waitFor(() => {
      expect(screen.getByText('⟦notifications.noChannels⟧')).toBeDefined();
      expect(screen.getByText('⟦notifications.rulesNoChannels⟧')).toBeDefined();
    });

    const headings = screen.getAllByRole('heading');

    expect(headings.map((node) => [node.tagName, node.textContent])).toEqual([
      ['H1', '⟦notifications.title⟧'],
      ['H2', '⟦smtp.title⟧'],
      ['H2', '⟦notifications.channels⟧'],
      ['H2', '⟦notifications.rules⟧'],
      ['H2', '⟦notificationTemplates.title⟧'],
    ]);
  });
});

/**
 * Defect found by manual check of `/admin/notifications`: `ChannelsPanel`
 * and `RulesMatrixPanel` read `listNotificationChannels()` under DIFFERENT React Query
 * cache keys (`['notification-channels']` versus the local
 * `['notifications', 'channels']` in `RulesMatrixPanel`). After a channel was
 * created `ChannelsPanel` invalidated only its own entry — the channels table
 * updated instantly, while `RulesMatrixPanel` kept showing "no channels
 * defined" until something else (a full page remount, `F5`) forced
 * a refetch.
 *
 * ⛔ The proof is built on ONE render of the page: `show()` is called
 * exactly once, the mutation goes through the real `ChannelsPanel` form, and
 * the check is on the same DOM tree. A second `render()` after the mutation
 * would mask the defect: a new `QueryClient` would not have the old (wrong)
 * cache, and the test would be green even before the fix.
 */
describe('NotificationsPage: ChannelsPanel і RulesMatrixPanel діляться одним кешем каналів', () => {
  it('новостворений канал одразу видно в RulesMatrixPanel, без перемонтування сторінки', async () => {
    let channels: NotificationChannel[] = [];

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const path = String(input).split('?')[0] ?? '';
        const method = (init?.method ?? 'GET').toUpperCase();

        if (path === '/api/v1/notifications/channels' && method === 'GET') {
          return json(channels);
        }

        if (path === '/api/v1/notifications/channels' && method === 'POST') {
          const body = JSON.parse(String(init?.body ?? '{}')) as {
            name: string;
            kind: NotificationChannel['kind'];
            settings?: NotificationChannel['settings'];
          };

          const created: NotificationChannel = {
            id: 1,
            name: body.name,
            kind: body.kind,
            isEnabled: true,
            hasSecret: false,
            modifiedAt: '2026-09-23T10:00:00Z',
            settings: body.settings ?? {},
            transportFromConfiguration: true,
            transportConfigured: true,
          };

          channels = [...channels, created];
          return json(created, 201);
        }

        if (path === '/api/v1/notifications/smtp') return json(Smtp);
        if (path === '/api/v1/notifications/rules') return json(Matrix);

        if (path === '/api/v1/notifications/deliveries') {
          return json({ items: [], nextCursor: null, totalCount: 0 });
        }

        throw new Error(`Непередбачена адреса: ${method} ${path}`);
      }),
    );

    // ⛔ The only render call in the whole test — see the comment above `describe`.
    show();

    // Initial, empty stand: both blocks say "no channels" — each with
    // ITS OWN key (`ChannelsPanel` — `notifications.noChannels`,
    // `RulesMatrixPanel` — `notifications.rulesNoChannels`).
    await waitFor(() => {
      expect(screen.getByText('⟦notifications.noChannels⟧')).toBeDefined();
      expect(screen.getByText('⟦notifications.rulesNoChannels⟧')).toBeDefined();
    });

    fireEvent.click(screen.getByText(/notifications\.addChannel⟧/));

    const nameInput = await screen.findByLabelText(/notifications\.channelName⟧/);
    fireEvent.change(nameInput, { target: { value: 'Ops mailbox' } });

    fireEvent.click(screen.getByText(/common\.save⟧/));

    // `ChannelsPanel` sees its own mutation — that is expected even before the fix.
    await screen.findByRole('cell', { name: 'Ops mailbox' });

    /*
     * ⛔ Main assertion. Before the shared-cache fix there would remain
     * `⟦notifications.rulesNoChannels⟧` in `RulesMatrixPanel` — the cache key by
     * which the `ChannelsPanel` mutation invalidated did not match the key by
     * which `RulesMatrixPanel` read, so the second data request did not go out at all.
     */
    await waitFor(() => {
      expect(screen.queryByText('⟦notifications.noChannels⟧')).toBeNull();
      expect(screen.queryByText('⟦notifications.rulesNoChannels⟧')).toBeNull();
    });

    expect(screen.getByRole('columnheader', { name: 'Ops mailbox' })).toBeDefined();
  }, 30_000);
});
