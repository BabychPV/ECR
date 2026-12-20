import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ConsistencyIssuesPage } from '@/pages/admin/ConsistencyIssuesPage';

/**
 * The screen shows the FINDINGS THEMSELVES, not their count.
 *
 * ⛔ This response was exactly what was missing: `aud.ConsistencyIssue` had been written since
 * the first day of `ConsistencyCheckJob`, but the product showed only the counter
 * `ecr.consistency.issues` with a `kind` label — "there are 12 `BROKEN_FK` findings" without
 * any way to learn where exactly. So the test checks not "the page
 * rendered", but that the screen has the finding TEXT, its rule code and
 * the identifier of the affected entity.
 *
 * ⛔ Mutation probe (RED → GREEN, by hand): if you remove the cell with
 * `issue.message` (`<Table.Td>{issue.message}</Table.Td>`) — i.e. leave
 * the table, labels, badges and pagination in place — the test fails at the very first
 * expectation. The verbatim failure text is given in the PR description.
 */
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

/**
 * ⚠ The profile (`/api/v1/me`) is a separate response: the screen asks for the permission for the
 * "check now" action, and the findings page in place of the profile is not a profile.
 */
function respondWith(body: unknown): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(
      async (input: RequestInfo | URL) =>
        new Response(
          JSON.stringify(String(input).endsWith('/api/v1/me') ? { permissions: [] } : body),
          {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          },
        ),
    ),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={['/admin/consistency']}>
        <QueryClientProvider client={client}>
          <ConsistencyIssuesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ConsistencyIssuesPage: знахідки видно поіменно, а не лише числом', () => {
  it('показує текст знахідки, код правила і зачеплену сутність', async () => {
    respondWith({ items: [Finding], nextCursor: null, totalCount: null });
    show();

    // ⛔ Main assertion: the screen shows the finding TEXT itself — the one thing
    // that answers "where exactly", which the counter did not give.
    expect(await screen.findByText(Finding.message)).toBeTruthy();

    // Rule code and entity — without them the row cannot be tied to the database by hand.
    expect(screen.getByText(Finding.ruleCode)).toBeTruthy();
    expect(screen.getByText(`${Finding.entityType} · ${String(Finding.entityId)}`)).toBeTruthy();
  });

  it('конверт каталогу показується мовою інтерфейсу, без сирого JSON і без підпису «не перекладається»', async () => {
    // ⛔ Live audit 12.11: the English interface showed Ukrainian service sentences of the job. Now
    // `ConsistencyCheckJob` writes an envelope `{"k":"consistency.finding.<RULE>","p":{…}}`. The catalog in the test is empty,
    // so `t()` returns the marker `⟦key (parameters)⟧` — by which one sees the envelope was translated, not shown raw.
    // RED before the fix: the screen showed `issue.message` as is — raw JSON — and a language label under the table.
    const message = JSON.stringify({
      k: 'consistency.finding.BROKEN_FK',
      p: { rowId: '4021', instanceId: '77', period: '202601' },
    });
    respondWith({ items: [{ ...Finding, message }], nextCursor: null, totalCount: null });
    show();

    expect(
      await screen.findByText('⟦consistency.finding.BROKEN_FK (rowId=4021, instanceId=77, period=202601)⟧'),
    ).toBeTruthy();
    expect(screen.queryByText(message)).toBeNull();
    expect(screen.queryByText('⟦consistency.messageLanguage⟧')).toBeNull();
  });

  it('стара знахідка (не конверт) — як є, з підписом про мову', async () => {
    respondWith({ items: [Finding], nextCursor: null, totalCount: null });
    show();

    expect(await screen.findByText(Finding.message)).toBeTruthy();
    expect(screen.getByText('⟦consistency.messageLanguage⟧')).toBeTruthy();
  });

  it('порожній журнал показує пояснення, а не порожню таблицю', async () => {
    // ⚠ The flip side: "no findings" must read as a system state, not
    // as a broken screen (`FR-14.23`). Without it an empty table without any
    // caption looks the same as a failed request.
    respondWith({ items: [], nextCursor: null, totalCount: null });
    show();

    expect(await screen.findByText('⟦consistency.empty⟧')).toBeTruthy();
    expect(screen.queryByRole('table')).toBeNull();
  });

  it('фільтр «лише нерозв’язані» увімкнений за замовчуванням і йде в запит', async () => {
    // ⚠ The log accumulates findings from every nightly run. If the default
    // were the full list, the first thing the administrator saw would be a pile of already
    // closed rows, among which a fresh finding is unnoticeable.
    respondWith({ items: [], nextCursor: null, totalCount: null });
    show();

    await screen.findByText('⟦consistency.empty⟧');

    const calls = (globalThis.fetch as unknown as { mock: { calls: unknown[][] } }).mock.calls;
    const urls = calls.map((call) => String(call[0]));

    expect(urls.some((url) => url.includes('openOnly=true'))).toBe(true);
  });
});
