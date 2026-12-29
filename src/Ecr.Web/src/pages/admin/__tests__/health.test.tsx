import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { HealthPage, withDbDescription } from '@/pages/admin/HealthPage';

/**
 * The health dashboard reads the same response the server returns.
 *
 * ⛔ The sample is **shared**: `tests/Ecr.TestKit/Fixtures/health-response.json`
 * is read both by the server test `Report_shape_matches_the_shared_sample` and by this one.
 * A client-only sample would prove nothing: the very divergence between what
 * the client considers the response and what the server sends is `A7-04`.
 *
 * Defect: the client read `entries` as a dictionary, the server wrote `checks` as an array.
 * `Object.entries(undefined ?? {})` does not fail — the dashboard opened empty and
 * looked exactly like a healthy system with no registered checks.
 */
const sample = JSON.parse(
  readFileSync(
    path.resolve(process.cwd(), '../../tests/Ecr.TestKit/Fixtures/health-response.json'),
    'utf8',
  ),
) as { status: string; checks: { name: string; status: string; description: string }[] };

function respond(body: unknown, status = 200): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    ),
  );
}

function show(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <HealthPage />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('C-08: опис перевірки «db» для адміністратора', () => {
  const entry = (name: string, description: string | null) => ({
    name,
    status: 'Degraded',
    description,
    durationMs: 1,
    data: {},
  });
  const generic = 'details are available to administrators';

  it('нейтральна фраза /health/ready замінюється повним описом із /health/db', () => {
    const ready = { status: 'Degraded', totalDurationMs: 1, checks: [entry('db', generic), entry('jobs', 'jobs generic')] };
    const db = { status: 'Degraded', totalDurationMs: 1, checks: [entry('db', 'RCSI is off; run the script')] };

    const merged = withDbDescription(ready, db);

    expect(merged?.checks.find((c) => c.name === 'db')?.description).toBe('RCSI is off; run the script');
    expect(merged?.checks.find((c) => c.name === 'jobs')?.description).toBe('jobs generic');
  });

  it('конкретну причину, яку вже назвав /health/ready, не перекриває', () => {
    const ready = { status: 'Degraded', totalDurationMs: 1, checks: [entry('db', 'RCSI is disabled')] };
    const db = { status: 'Degraded', totalDurationMs: 1, checks: [entry('db', 'long description')] };

    expect(withDbDescription(ready, db)?.checks[0]?.description).toBe('RCSI is disabled');
  });

  it('повного опису немає — звіт лишається як є', () => {
    const ready = { status: 'Degraded', totalDurationMs: 1, checks: [entry('db', generic)] };

    expect(withDbDescription(ready, undefined)).toBe(ready);
    expect(withDbDescription(ready, { ...ready, checks: [entry('db', null)] })).toBe(ready);
  });
});

describe('Дашборд здоров’я', () => {
  it('показує кожну перевірку зі справжньої відповіді сервера', async () => {
    respond(sample);
    show();

    for (const check of sample.checks) {
      expect(await screen.findByText(check.name)).toBeDefined();
      // ⚠ `findAll`: the description of a non-`Healthy` check is also repeated by the banner (UI-39).
      expect(await screen.findAllByText(check.description)).not.toHaveLength(0);
    }
  });

  it('показує подробиці бази з перевірки «db»', async () => {
    respond(sample);
    show();

    // Exactly what `/health/db` exists for (ARCH-7 item 5).
    expect(await screen.findAllByText('Enterprise')).not.toHaveLength(0);

    // ⛔ Audit pass 8, lane6, item 7: the human label via the catalog, not the raw
    // field name. This test does NOT load the catalog (like the rest of the file — see
    // `⟦health.noChecks⟧` below), so `t()` returns the marked key, not
    // a ready translation: the key itself is the proof that the string went through `t()`,
    // and not through a bare `{key}`.
    expect(await screen.findAllByText('⟦health.database.effectiveMode⟧')).not.toHaveLength(0);
  });

  it(
    'аудит-пас 8, lane6, п.7: панель бази не показує сирі camelCase-імена полів',
    async () => {
      respond(sample);
      show();

      await screen.findAllByText('⟦health.database.effectiveMode⟧');

      // ⛔ Mutation proof: returning `{key}` instead of `{fieldLabel(key)}` in
      // `HealthPage.tsx` turns this test red — `effectiveMode` would again
      // appear in the DOM literally, instead of a marked catalog key.
      expect(screen.queryByText('effectiveMode')).toBeNull();
      expect(screen.queryByText('rcsi')).toBeNull();
      expect(screen.queryByText('archiveBatchSize')).toBeNull();
      expect(screen.queryByText('majorVersion')).toBeNull();
    },
  );

  it('ФВ-14.22: невдалий запит НЕ виглядає як порожній дашборд (A7-04)', async () => {
    respond(
      {
        title: 'Недоступно',
        status: 503,
        errorCode: 'ECR-SYS-0503',
        correlationId: 'cid-health-1',
      },
      503,
    );
    show();

    // ⛔ Main assertion. Before the fix there was an empty grid of cards —
    // i.e. a screen indistinguishable from a healthy system.
    const alerts = await screen.findAllByRole('alert');
    expect(alerts.length).toBeGreaterThan(0);
    expect(alerts.map((a) => a.textContent).join(' ')).toContain('ECR-SYS-0503');
  });

  it('порожній перелік перевірок пояснюється, а не мовчить', async () => {
    respond({ status: 'Healthy', totalDurationMs: 1, checks: [] });
    show();

    expect(await screen.findByText('⟦health.noChecks⟧')).toBeDefined();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  /**
   * The `partial` state (directive B3, `PR nav-arch #6`) — a page with several
   * INDEPENDENT requests shows a PART of the data while the rest is still loading or
   * failed, instead of blanking the whole page because of one section.
   *
   * ⛔ `HealthPage` mounts TWO separate `<AsyncBoundary>`s (`ready`/`db`) — exactly
   * this composition, not a new field of one boundary, is the implementation of `partial`
   * (see the comment in `AsyncBoundary.tsx`). The test proves this not by reading the code but by
   * DIFFERENT responses to TWO different paths at once.
   */
  it('ФВ-B3 partial: /health/ready відмовляє, /health/db тим часом показує дані — обидві секції видно НЕЗАЛЕЖНО', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);

        if (url.includes('/health/ready')) {
          return new Response(
            JSON.stringify({
              title: 'Недоступно',
              status: 503,
              errorCode: 'ECR-SYS-0503',
              correlationId: 'cid-partial-1',
            }),
            { status: 503, headers: { 'Content-Type': 'application/json' } },
          );
        }

        if (url.includes('/health/db')) {
          return new Response(JSON.stringify(sample), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
        }

        return new Response(JSON.stringify(null), { status: 200 });
      }),
    );

    show();

    // ⛔ Main assertion: BOTH sections are visible AT THE SAME TIME, each in ITS OWN
    // state. If one boundary wrongly blanked its neighbor (a shared state instead of
    // two independent `<AsyncBoundary>`s), "effectiveMode" below would not
    // appear next to the error above.
    const alerts = await screen.findAllByRole('alert');
    expect(alerts.map((a) => a.textContent).join(' ')).toContain('ECR-SYS-0503');

    expect(await screen.findAllByText('⟦health.database.effectiveMode⟧')).not.toHaveLength(0);
    expect(await screen.findAllByText('Enterprise')).not.toHaveLength(0);
  });
});

/**
 * Audit U2: `/health/ready` answers `503` when the aggregate state is `Unhealthy`,
 * and exactly then the body carries the report — which check failed. The page must show
 * the report with a "not ready" mark, and a generic error only when there is no report.
 */
describe('Дашборд здоров’я: 503 від /health/ready (аудит U2)', () => {
  const unhealthy = {
    status: 'Unhealthy',
    totalDurationMs: 12.5,
    checks: [
      { name: 'db', status: 'Unhealthy', description: 'Database is unreachable.', durationMs: 10, data: {} },
      { name: 'jobs', status: 'Healthy', description: 'Scheduler is running.', durationMs: 1, data: {} },
    ],
  };

  /**
   * `/health/ready` answers with what `ready` gives; the remaining paths — with the sample.
   * ⚠ The network failure is a real rejected promise from `fetch`, not
   * `mockRejectedValue`: the proof goes through the whole `apiFetch` → request path.
   */
  function stubReady(ready: () => Promise<Response>): void {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        if (String(input).includes('/health/ready')) return ready();

        return new Response(JSON.stringify(sample), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );
  }

  function json503(body: unknown): () => Promise<Response> {
    return () =>
      Promise.resolve(
        new Response(JSON.stringify(body), {
          status: 503,
          headers: { 'Content-Type': 'application/json' },
        }),
      );
  }

  it('503 зі звітом показує стан кожного компонента і позначку «не готова», а не помилку запиту', async () => {
    stubReady(json503(unhealthy));
    show();

    expect(await screen.findAllByText('Database is unreachable.')).not.toHaveLength(0);
    expect(await screen.findByText('Scheduler is running.')).toBeDefined();

    const alerts = await screen.findAllByRole('alert');
    const text = alerts.map((a) => a.textContent).join(' ');
    expect(text).toContain('⟦health.notReady⟧');
    // ⛔ A generic transport error — exactly what was shown before the fix.
    expect(text).not.toContain('HTTP-503');
  });

  it('200 не показує позначку «не готова»', async () => {
    stubReady(() =>
      Promise.resolve(
        new Response(JSON.stringify(sample), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    );
    show();

    expect(await screen.findByText(sample.checks[0]!.description)).toBeDefined();
    expect(screen.queryByText('⟦health.notReady⟧')).toBeNull();
  });

  it('503 без тіла показує помилку запиту, а не порожній звіт', async () => {
    stubReady(() => Promise.resolve(new Response(null, { status: 503 })));
    show();

    const alerts = await screen.findAllByRole('alert');
    expect(alerts.map((a) => a.textContent).join(' ')).toContain('HTTP-503');
    expect(screen.queryByText('⟦health.notReady⟧')).toBeNull();
  });

  it('503 з тілом не тієї форми (перевірка без імені) показує помилку запиту', async () => {
    stubReady(json503({ status: 'Unhealthy', totalDurationMs: 1, checks: [{ status: 'Unhealthy' }] }));
    show();

    const alerts = await screen.findAllByRole('alert');
    expect(alerts.map((a) => a.textContent).join(' ')).toContain('HTTP-503');
    expect(screen.queryByText('⟦health.notReady⟧')).toBeNull();
  });

  it('мережева відмова показує помилку запиту', async () => {
    stubReady(() => Promise.reject(new TypeError('Failed to fetch')));
    show();

    const alerts = await screen.findAllByRole('alert');
    expect(alerts.length).toBeGreaterThan(0);
    expect(screen.queryByText('⟦health.notReady⟧')).toBeNull();
    expect(screen.queryByText('Database is unreachable.')).toBeNull();
  });

  it('F322: a poll that fails leaves the last report, but its states look old, not green', async () => {
    let down = false;
    stubReady(() =>
      down
        ? Promise.reject(new TypeError('Failed to fetch'))
        : Promise.resolve(new Response(JSON.stringify({ ...sample, status: 'Healthy' }), { status: 200, headers: { 'Content-Type': 'application/json' } })),
    );
    const client = show();
    await screen.findByText(sample.checks[0]!.description);
    const badges = (): number => document.querySelectorAll('.mantine-Badge-root').length;
    await waitFor(() => expect(badges()).toBeGreaterThan(1));
    expect(document.querySelector('[data-old-state]')).toBeNull();

    down = true;
    await client.invalidateQueries({ queryKey: ['health', 'ready'] });

    await waitFor(() => expect(document.querySelector('[data-not-read-again]')).not.toBeNull());
    expect(screen.getByText(sample.checks[0]!.description)).toBeDefined();
    // The summary and every check: a muted text with the time in place of the badge.
    expect(document.querySelectorAll('[data-old-state]')).toHaveLength(sample.checks.length + 1);
    expect(badges()).toBe(0);
  });
});
