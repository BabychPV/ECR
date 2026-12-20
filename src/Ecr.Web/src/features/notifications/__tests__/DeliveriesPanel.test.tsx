import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { DeliveriesPanel } from '@/features/notifications/DeliveriesPanel';
import type { NotificationDelivery, NotificationDeliveryPage } from '@/features/notifications/api';
import { renderWithQuery } from '@/test/render';

/**
 * Delivery log: a failed request ≠ "there were no notifications" (`L10`).
 *
 * ⛔ The most expensive defect of this block is not a breakage but a SILENT UNTRUTH. The delivery
 * log is a statement about the past: "here is everything the system tried to
 * send". A table without rows under such a heading reads unambiguously —
 * "there were no notifications" — and if in fact `GET …/deliveries` FAILED,
 * the app told an untruth that looks exactly like the truth. After that the operator
 * does not look for why the email did not arrive: they already "know" that there
 * was no email.
 *
 * Five cases, and the second of them is mandatory:
 *
 * - **A** — the request failed: the reason with its code is visible, there is NO TABLE AT ALL;
 * - **B** (mirror) — rows arrived: the table is in place, there is no banner. Without
 *   this case A could be "fixed" with a component that never draws
 *   a table;
 * - **C** — the channel is already deleted (`channelName === null`): on screen the
 *   identifier is specifically in `<code>`, not as plain text. `tagName` is checked, not
 *   the presence of text: the number `4217` is visible on screen before the fix too, so
 *   an assertion about the text would be green on broken code;
 * - **D** — the log is TRULY empty (successful response): an explanation, not
 *   a "table without rows". This is the second half of A: telling "I don't know" from
 *   "there was nothing" is possible only by having both;
 * - **E** — "show more" reads the next page BY CURSOR, and the button
 *   disappears when there is no cursor any more.
 */

/** Test ceiling: the block comes up in jsdom within seconds. */
const SlowEnvTimeout = 30_000;

/**
 * The wait ceiling of the assertion itself is deliberately lower than the test ceiling: otherwise
 * `waitFor`/`findBy*` cannot compose their own failure, and the cause of the failure
 * vanishes behind "Test timed out".
 *
 * ⚠ This is not theory: on the mutation "an empty log draws a table without rows" with
 * equal ceilings the failure read exactly as "Test timed out in 30000ms" —
 * that is, the diagnostics the test was written for were lost.
 */
const AssertTimeout = 10_000;

/** Marked key: the catalogue is not loaded in tests, so `t()` returns exactly this. */
function key(name: string): string {
  return `⟦${name}⟧`;
}

/**
 * Server failure.
 *
 * ⚠ `messageKey` is REQUIRED: without it `problemText` hides `detail`
 * (showing a raw server sentence in a foreign language is forbidden), and the assertion about
 * the reason text would be green on any code — the banner simply would have nothing to
 * show. We also bind to the CODE with correlation anyway: they are shown
 * always and do not depend on the catalogue.
 */
const Refusal = {
  type: 'about:blank',
  title: 'Internal Server Error',
  status: 500,
  detail: 'журнал доставок прочитати не вдалося',
  errorCode: 'ECR-SYS-0500',
  correlationId: 'cid-deliveries-1',
  messageKey: 'err.ECR-SYS-0500.unexpected',
};

function delivery(overrides: Partial<NotificationDelivery>): NotificationDelivery {
  return {
    id: overrides.id ?? 1,
    at: overrides.at ?? '2026-09-20T08:15:42.1234567Z',
    channelId: overrides.channelId ?? 7,
    channelName: overrides.channelName === undefined ? 'Пошта бухгалтерії' : overrides.channelName,
    eventKind: overrides.eventKind ?? 'JobFailed',
    eventKey: overrides.eventKey ?? 'job:42',
    status: overrides.status ?? 'Failed',
    error: overrides.error === undefined ? 'SMTP 550 mailbox unavailable' : overrides.error,
  };
}

function page(items: NotificationDelivery[], nextCursor: string | null): NotificationDeliveryPage {
  return { items, nextCursor, totalCount: items.length };
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json',
    },
  });
}

/** The addresses the block actually called, in call order. */
let requested: string[] = [];

/**
 * A server that either refuses or serves pages IN TURN.
 *
 * ⚠ Exactly `fetch` is stubbed, not the `api.ts` module: this way the failure goes through
 * the whole real path (`apiFetch` → `EcrApiError` → `problemText` →
 * `ErrorAlert`), and the code with correlation in the banner is proven, not staged.
 */
function mockApi(answers: NotificationDeliveryPage[] | 'refuse'): void {
  requested = [];
  let call = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url);

      if (!url.includes('/api/v1/notifications/deliveries')) {
        throw new Error(`Немає мока для ${url}`);
      }

      if (answers === 'refuse') {
        return Promise.resolve(json(Refusal, 500));
      }

      // ⚠ The last response is repeated: an extra request must be VISIBLE in
      // `requested`, not silently fall onto a missing array element.
      const answer = answers[Math.min(call, answers.length - 1)];
      call += 1;

      return Promise.resolve(json(answer));
    }),
  );
}

function table(): HTMLElement | null {
  return screen.queryByRole('table');
}

/**
 * The failure banner is found by a STABLE CODE, not by role: `role="alert"`
 * in the block may be set by another `Alert` as well.
 */
function refusalBanner(): HTMLElement | undefined {
  return screen
    .queryAllByRole('alert')
    .find((element) => (element.textContent ?? '').includes('ECR-SYS-0500'));
}

function showMoreButton(): HTMLElement | null {
  return screen.queryByRole('button', { name: key('notifications.showMore') });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('DeliveriesPanel: відмова журналу не читається як «сповіщень не було»', () => {
  it(
    'А: запит відмовив — причина з кодом на екрані, таблиці НЕМАЄ',
    async () => {
      mockApi('refuse');
      renderWithQuery(<DeliveriesPanel />);

      const banner = await waitFor(
        () => {
          const found = refusalBanner();
          if (found === undefined) {
            throw new Error('немає банера з кодом відмови ECR-SYS-0500');
          }
          return found;
        },
        { timeout: AssertTimeout },
      );

      expect(banner.textContent ?? '').toContain('cid-deliveries-1');
      expect(banner.textContent ?? '').toContain('журнал доставок прочитати не вдалося');

      // ⛔ The main assertion: there is NO empty table under the log heading
      // AT ALL. Exactly that would be the untruth about the past.
      expect(table()).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'Б (дзеркало): рядки приїхали — таблиця на місці, банера немає',
    async () => {
      mockApi([page([delivery({ id: 11, channelName: 'Пошта бухгалтерії' })], null)]);
      renderWithQuery(<DeliveriesPanel />);

      // ⚠ First wait for the DATA: until then there is no table even with the right code
      // (skeleton), so both assertions below would be green on anything.
      await screen.findByText('Пошта бухгалтерії', {}, { timeout: AssertTimeout });

      expect(table()).not.toBeNull();
      expect(refusalBanner()).toBeUndefined();
    },
    SlowEnvTimeout,
  );

  it(
    'В: канал видалено — на екрані ідентифікатор у <code>, а не текстом',
    async () => {
      mockApi([page([delivery({ id: 12, channelId: 4217, channelName: null })], null)]);
      renderWithQuery(<DeliveriesPanel />);

      const shown = await screen.findByText('4217', {}, { timeout: AssertTimeout });

      // ⛔ Exactly the TAG is checked. The number is visible on screen even when it is
      // printed as bare text in the cell — that is, the assertion "4217 is
      // on screen" would stay green after breakage.
      expect(shown.tagName).toBe('CODE');

      // Why there is no name — the description of the `<code>` itself, and it is in tab order:
      // `title` is not reliably visible via keyboard or to a screen reader.
      expect(shown.hasAttribute('title')).toBe(false);
      expect(shown.tabIndex).toBe(0);
      expect(screen.queryAllByRole('code', { description: key('notifications.channelGone') })).toContain(shown);
    },
    SlowEnvTimeout,
  );

  it(
    'Г: журнал справді порожній — пояснення, а не таблиця без рядків',
    async () => {
      mockApi([page([], null)]);
      renderWithQuery(<DeliveriesPanel />);

      await screen.findByText(key('notifications.noDeliveries'), {}, { timeout: AssertTimeout });

      expect(screen.queryByText(key('notifications.noDeliveriesHint'))).not.toBeNull();
      expect(table()).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'Д: «показати ще» дочитує сторінку за курсором, далі кнопка зникає',
    async () => {
      mockApi([
        page([delivery({ id: 21, channelName: 'Пошта бухгалтерії' })], 'cursor-21'),
        page([delivery({ id: 22, channelName: 'Teams чергових' })], null),
      ]);
      renderWithQuery(<DeliveriesPanel />);

      await screen.findByText('Пошта бухгалтерії', {}, { timeout: AssertTimeout });

      const more = showMoreButton();
      if (more === null) throw new Error('після першої сторінки немає кнопки «показати ще»');

      fireEvent.click(more);

      // The second page is READ THROUGH: the first row stayed in place.
      await screen.findByText('Teams чергових', {}, { timeout: AssertTimeout });
      expect(screen.queryByText('Пошта бухгалтерії')).not.toBeNull();

      // ⛔ Exactly the CURSOR, not "the same again": without it the button would re-read
      // the first page, and the log would never show anything but its rows.
      expect(requested).toHaveLength(2);
      expect(requested[1] ?? '').toContain('cursor=cursor-21');

      await waitFor(
        () => {
          expect(showMoreButton()).toBeNull();
        },
        { timeout: AssertTimeout },
      );
    },
    SlowEnvTimeout,
  );
});
