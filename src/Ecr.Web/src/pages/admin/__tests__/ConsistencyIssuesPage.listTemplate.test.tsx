import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX } from 'react';
import { ConsistencyIssuesPage, severityState } from '@/pages/admin/ConsistencyIssuesPage';

/**
 * UI-20: the consistency log on the list template (mockup `screens-ops.js`
 * `/admin/consistency`, `35-consistency.png`).
 *
 * Guarded: the explanation under the heading; the severity band — only above the FULL
 * result; clicking an indicator filters; the drawer `?panel=issue-<id>`
 * opens via a keyboard button; "Run check now" — the main header action
 * only with the permission.
 */

const issue = (id: number, severity: number, resolvedAt: string | null = null): Record<string, unknown> => ({
  id,
  detectedAt: '2026-10-05T21:00:00Z',
  severity,
  ruleCode: `RULE_${String(id)}`,
  entityType: 'doc.TableRow',
  entityId: 4000 + id,
  message: `Знахідка ${String(id)}`,
  resolvedAt,
  resolvedByUserId: null,
});

const Findings = [issue(1, 3), issue(2, 3), issue(3, 2), issue(4, 1), issue(5, 3, '2026-10-06T03:00:00Z')];

const requested: string[] = [];

/** Breakdown by severity, as the SERVER counts it across the whole log (LS-E). */
const Totals = { errors: 12, warnings: 4, info: 1 };

function respondWith(page: unknown, permissions: string[] = [], jobs: Record<string, unknown[]> = {}): void {
  requested.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url);
      const body = url.endsWith('/api/v1/me')
        ? { permissions }
        : url.includes('/consistency/summary')
          ? { ...Totals, total: 17, lastDetectedAt: '2026-10-05T21:00:00Z' }
          : url.includes('/api/v1/jobs?')
            ? (Object.entries(jobs).find(([code]) => url.includes(encodeURIComponent(code)))?.[1] ?? [])
            : page;
      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

let location = '';

function LocationProbe(): JSX.Element | null {
  location = useLocation().search;
  return null;
}

function show(entry = '/admin/consistency'): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={[entry]}>
        <QueryClientProvider client={client}>
          <ConsistencyIssuesPage />
          <LocationProbe />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('severityState', () => {
  it('1 → Info, 2 → Warning, решта → Error (деградація в бік уваги)', () => {
    expect([1, 2, 3, 4].map(severityState)).toEqual(['Info', 'Warning', 'Error', 'Error']);
  });
});

describe('ConsistencyIssuesPage на шаблоні переліку (UI-20)', () => {
  it('пояснення під заголовком; смуга — розклад СЕРВЕРА (`totals`), не лічба сторінки', async () => {
    respondWith({ items: Findings, nextCursor: null, totalCount: 17, totals: Totals });
    show();

    await screen.findByText('Знахідка 1');
    // Exactly one explanation under the heading — in the explanation row, not a second `meta` (batch-2-a, defect 3).
    expect(screen.getAllByTestId('page-description').map((node) => node.textContent)).toEqual(['⟦consistency.description⟧']);
    expect(screen.getAllByText('⟦consistency.description⟧')).toHaveLength(1);

    const strip = screen.getByRole('group', { name: '⟦consistency.statsLabel⟧' });
    const value = (label: string): string =>
      within(strip).getByText(label).closest('[data-stat]')?.querySelector('[data-stat-value]')?.textContent ?? '';

    // ⛔ Mutation proof: bring back the count over the loaded page — it will be
    // 3/1/1 instead of 12/4/1, i.e. the first hundred would pass itself off as the whole log.
    expect(value('⟦consistency.statErrors⟧')).toBe('12');
    expect(value('⟦consistency.statWarnings⟧')).toBe('4');
    expect(value('⟦consistency.statInfo⟧')).toBe('1');
  });

  it('є наступна сторінка — смуга лишається: числа з сервера, а не з першої сотні', async () => {
    respondWith({ items: Findings, nextCursor: 'c2', totalCount: 17, totals: Totals });
    show();

    await screen.findByText('Знахідка 1');
    expect(screen.getByRole('group', { name: '⟦consistency.statsLabel⟧' })).toBeTruthy();
  });

  it('відповіді з підсумками ще немає — смуги немає, а не нулі', async () => {
    respondWith({ items: Findings, nextCursor: null, totalCount: null, totals: null });
    show();

    await screen.findByText('Знахідка 1');

    // ⛔ Mutation proof: replace the condition with `totals ?? { errors: 0, … }` —
    // a band with zeros would appear, i.e. "no errors" that nobody counted.
    expect(screen.queryByRole('group', { name: '⟦consistency.statsLabel⟧' })).toBeNull();
  });

  it('клац по показнику просить сервер відфільтрувати вагу і пише її в адресу', async () => {
    respondWith({ items: Findings, nextCursor: null, totalCount: 17, totals: Totals });
    show();

    await screen.findByText('Знахідка 1');
    fireEvent.click(screen.getByRole('button', { name: /⟦consistency.statWarnings⟧/ }));

    // ⚠ Severity is a SERVER filter (LS-E): the log is cursor-based, and a filter over the
    // loaded hundred would skip the rest. The severity code is 2 (`ValidationSeverity`).
    await waitFor(() => {
      expect(requested.some((url) => url.includes('/consistency/issues') && url.includes('&severity=2'))).toBe(true);
    });
    expect(location).toContain('severity=Warning');
  });

  it('шторка знахідки — кнопкою в рядку, адреса ?panel=issue-<id>', async () => {
    respondWith({ items: Findings, nextCursor: null, totalCount: 17, totals: Totals });
    show();

    fireEvent.click(await screen.findByRole('button', { name: 'Знахідка 3' }));

    const drawer = await screen.findByRole('dialog', { name: /RULE_3/ });
    expect(location).toContain('panel=issue-3');
    expect(await within(drawer).findByText('doc.TableRow · 4003')).toBeTruthy();
  });

  it('число в шапці — весь журнал за прапорцем (`GET /consistency/summary`)', async () => {
    respondWith({ items: Findings, nextCursor: 'c2', totalCount: 17, totals: Totals });
    show();

    await screen.findByText('Знахідка 1');
    await waitFor(() => {
      expect(requested.some((url) => url.endsWith('/api/v1/consistency/summary?openOnly=true'))).toBe(true);
    });
    expect(await screen.findByText('17')).toBeTruthy();
  });

  it('«Run check now» — головна дія шапки, лише з правом System.RunJob', async () => {
    respondWith({ items: Findings, nextCursor: null, totalCount: 17, totals: Totals }, []);
    show();

    await screen.findByText('Знахідка 1');
    expect(screen.queryByRole('button', { name: '⟦consistency.runNow⟧' })).toBeNull();
  });
});

describe('журнал — знімок на момент перевірки (рішення людини 12.11)', () => {
  it('без стану «відкрито/розв’язано» і без перемикача «лише нерозв’язані»', async () => {
    // ⛔ The check DELETES a false finding, so the row state and the toggle distinguish nothing.
    respondWith({ items: Findings, nextCursor: null, totalCount: 17, totals: Totals });
    show();

    await screen.findByText('Знахідка 1');
    expect(document.querySelector('[data-issue-state]')).toBeNull();
    expect(screen.queryByText('⟦consistency.state⟧')).toBeNull();
    expect(screen.queryByRole('checkbox', { name: '⟦consistency.openOnly⟧' })).toBeNull();
  });

  it('момент останньої успішної перевірки — свіжіший із нічного й ручного прогону', async () => {
    respondWith({ items: Findings, nextCursor: null, totalCount: 17, totals: Totals }, [], {
      'Ecr.Infrastructure.Jobs.ConsistencyCheckJob': [{ updatedAt: '2026-11-11T00:15:01Z' }],
      'Ecr.Application.Ports.IConsistencyCheckJob': [{ updatedAt: '2026-11-12T13:01:45Z' }],
    });
    show();

    const line = await waitFor(() => {
      const found = document.querySelector<HTMLElement>('[data-last-check]');
      expect(found).not.toBeNull();
      return found as HTMLElement;
    });
    expect(line.textContent).toContain('⟦consistency.lastCheck⟧');
    expect(requested.some((url) => url.includes('state=Succeeded') && url.includes('IConsistencyCheckJob'))).toBe(true);
    // The fresher one is the manual 12.11, not the nightly 11.11.
    expect(line.querySelector('time')?.getAttribute('datetime')).toBe('2026-11-12T13:01:45Z');
  });

  it('успішних прогонів у записах немає — рядка немає, а не вигаданий час', async () => {
    respondWith({ items: Findings, nextCursor: null, totalCount: 17, totals: Totals });
    show();

    await screen.findByText('Знахідка 1');
    expect(document.querySelector('[data-last-check]')).toBeNull();
  });
});

describe('«Скинути фільтри» у порожньому переліку (N4)', () => {
  it('скидає вагу і код правила разом, а не лише вагу', async () => {
    respondWith({ items: [], nextCursor: null, totalCount: 0, totals: Totals });
    show('/admin/consistency?severity=Error&ruleCode=ZZ');

    const clear = await waitFor(() => {
      const found = document.querySelector<HTMLElement>('[data-table-clear-filters="true"]');
      expect(found).not.toBeNull();

      return found as HTMLElement;
    });
    fireEvent.click(clear);

    await waitFor(() => {
      expect(location).not.toContain('severity');
      expect(location).not.toContain('ruleCode');
    });
  });

  it('лише код правила в адресі — кнопка скидання є (раніше її не було)', async () => {
    respondWith({ items: [], nextCursor: null, totalCount: 0, totals: Totals });
    show('/admin/consistency?ruleCode=ZZ');

    await waitFor(() => expect(document.querySelector('[data-table-clear-filters="true"]')).not.toBeNull());
  });
});
