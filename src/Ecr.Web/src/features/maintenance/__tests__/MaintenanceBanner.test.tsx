import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MaintenanceBanner } from '@/features/maintenance/MaintenanceBanner';
import { MaintenancePollMs, type MaintenanceWindowView } from '@/features/maintenance/maintenanceWindowApi';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (етап 7, порція 2, P7b): банер вікна обслуговування в оболонці — оголошення (рік і час старту в поясі
 * читача), пауза, нічого без вікна; опитування раз на хвилину, без запиту при `enabled = false`. Тексти — справжній
 * en-каталог сіду.
 *
 * ⛔ Мутації (локально): показувати час як є (`startsAtUtc`) — червоний «пояс читача»; гілку `Paused` малювати як
 * оголошення — червоний «пауза»; `refetchInterval` прибрати — червоний «опитування».
 */

configure({ asyncUtilTimeout: 30_000 });

const Catalog: Record<string, string> = {};
for (const row of readSeedEnCatalog().matchAll(/\(N'([^']+)',\s*N'[a-z]{2}',\s*N'((?:[^']|'')*)'/g)) {
  Catalog[row[1] ?? ''] = (row[2] ?? '').replace(/''/g, "'");
}

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function serve(view: MaintenanceWindowView): string[] {
  const reads: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';
      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      reads.push(path);
      if (path.endsWith('/maintenance/window')) return json(view);
      return json(null);
    }),
  );
  return reads;
}

async function show(enabled = true): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MaintenanceBanner enabled={enabled} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/**
 * Час старту в поясі читача (тут — поясі процесу тестів), 24-годинний запис. ⚠ Пояс процесу не перемикається з тесту
 * (воркер vitest), тому очікування рахується з `Date`, а «не UTC» перевіряється, лише коли пояс не UTC (локально — так).
 */
const Starts = '2026-12-16T04:00:00Z';
const StartsLocal = ((d: Date) => `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`)(new Date(Starts));
const ReaderIsUtc = new Date(Starts).getTimezoneOffset() === 0;

afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('банер вікна обслуговування', () => {
  it('оголошення: рік і час старту в поясі читача, тон info, ввічлива жива область', async () => {
    serve({ window: { state: 'Announced', year: 2025, startsAtUtc: Starts, expiresAtUtc: '2026-12-16T08:30:00Z' } });
    await show();

    const banner = await screen.findByTestId('maintenance-window-banner');
    expect(banner.getAttribute('data-tone')).toBe('info');
    expect(banner.getAttribute('role')).toBe('status');
    expect(banner.textContent).toContain('Archive transfer scheduled');
    expect(banner.textContent).toContain('The data of 2025 will be moved to the archive starting at');
    expect(banner.textContent).toContain(StartsLocal);
    if (!ReaderIsUtc) expect(banner.textContent).not.toContain('04:00');
    expect(banner.textContent).not.toContain('{');
  });

  it('пауза: попередження про перенесення, що йде, без часу старту', async () => {
    serve({ window: { state: 'Paused', year: 2024, startsAtUtc: Starts, expiresAtUtc: '2026-12-16T08:30:00Z' } });
    await show();

    const banner = await screen.findByTestId('maintenance-window-banner');
    expect(banner.getAttribute('data-tone')).toBe('warning');
    expect(banner.getAttribute('role')).toBe('alert');
    expect(banner.textContent).toContain('Archive transfer in progress');
    expect(banner.textContent).toContain('The data of 2024 are being moved to the archive.');
    expect(banner.textContent).not.toContain(StartsLocal);
  });

  it('вікна немає — нічого не малюється', async () => {
    const reads = serve({ window: null });
    await show();

    await vi.waitFor(() => expect(reads).toContain('/api/v1/maintenance/window'));
    expect(screen.queryByTestId('maintenance-window-banner')).toBeNull();
  });

  it('enabled = false — немає ні запиту, ні банера', async () => {
    const reads = serve({ window: { state: 'Paused', year: 2024, startsAtUtc: Starts, expiresAtUtc: '2026-12-16T08:30:00Z' } });
    await show(false);
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(reads.filter((path) => path.endsWith('/maintenance/window'))).toEqual([]);
    expect(screen.queryByTestId('maintenance-window-banner')).toBeNull();
  });

  it('опитування — раз на хвилину, не частіше', async () => {
    expect(MaintenancePollMs).toBe(60_000);
    const reads = serve({ window: null });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    await show();
    await vi.waitFor(() => expect(reads.filter((path) => path.endsWith('/maintenance/window'))).toHaveLength(1));

    await vi.advanceTimersByTimeAsync(MaintenancePollMs - 5_000);
    expect(reads.filter((path) => path.endsWith('/maintenance/window'))).toHaveLength(1);

    await vi.advanceTimersByTimeAsync(10_000);
    await vi.waitFor(() => expect(reads.filter((path) => path.endsWith('/maintenance/window'))).toHaveLength(2));
  });
});
