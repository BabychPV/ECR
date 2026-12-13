import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ProjectSummary } from '@/features/projects/projectYear';
import { StreamEnforcementSection } from '@/features/projects/StreamEnforcementSection';
import { formatDate } from '@/shared/format';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (етап 4, рішення 13.12): розділ «PI stream rules» налаштувань проєкту — стан суворих правил потоків,
 * увімкнення з перевіркою прив'язок (порушення вимикають кнопку) і ОБОВ'ЯЗКОВОЮ причиною, вимкнення — лише причина;
 * архівний проєкт — лише читання; без гранта — без дії. Тексти — справжній en-каталог.
 *
 * ⛔ Мутації (локально): у `StreamEnforcementDialog` прибрати `preview.data?.canEnable !== true` з причин вимкнення —
 * червоний «порушення: перелік помилкою…»; слати `reason` без `trim()` — червоний перший тест діалогу.
 */

configure({ asyncUtilTimeout: 30_000 });

const Catalog: Record<string, string> = {};
for (const row of readSeedEnCatalog().matchAll(/\(N'([^']+)',\s*N'[a-z]{2}',\s*N'((?:[^']|'')*)'/g)) {
  Catalog[row[1] ?? ''] = (row[2] ?? '').replace(/''/g, "'");
}

interface Sent {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

const day = (y: number, m: number, d: number): string =>
  formatDate(new Date(Date.UTC(y, m - 1, d)), { dateStyle: 'medium', timeZone: 'UTC' });

const Project = {
  id: 7, code: 'PRJ', status: 'Active', periodKind: 'Monthly', timeZoneId: 'Asia/Atyrau', streamEnforcement: 'Legacy',
} as unknown as ProjectSummary;

const Violations = [
  { calcSubjectId: 3, streamCode: 'FLARE_A', kind: 'DatesOverlap', otherProjectId: 8, otherProjectCode: 'KSH_2026', otherPeriodStart: '2026-01-01', otherPeriodEnd: '2026-12-31', otherTimeZoneId: 'Asia/Atyrau' },
  { calcSubjectId: 4, streamCode: 'TOX_B', kind: 'TimeZonesDiffer', otherProjectId: 9, otherProjectCode: 'AKT_2027', otherPeriodStart: '2027-01-01', otherPeriodEnd: '2027-12-31', otherTimeZoneId: 'Asia/Aqtobe' },
  { calcSubjectId: 5, streamCode: 'SECRET_C', kind: 'DatesOverlap', otherProjectId: null, otherProjectCode: null, otherPeriodStart: null, otherPeriodEnd: null, otherTimeZoneId: null },
];

function serve(
  options: { readonly violations?: boolean; readonly total?: number; readonly refuse?: boolean; readonly ownerless?: boolean } = {},
): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = String(init?.method ?? 'GET');
      const body = init?.body === undefined || init.body === null ? null : (JSON.parse(String(init.body)) as unknown);

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (method !== 'GET') sent.push({ method, path, body });

      if (path.endsWith('/projects/7/stream-enforcement/preview')) {
        const violations = options.violations === true ? Violations : [];
        return json({
          projectId: 7, level: 'Legacy', violations, totalViolations: options.total ?? violations.length, canEnable: violations.length === 0,
          monthsWithoutOwner: options.ownerless === true ? 2 : 0, rowsWithoutOwner: options.ownerless === true ? 17 : 0,
        });
      }
      if (path.endsWith('/projects/7/stream-enforcement')) {
        return options.refuse === true
          ? json(
              {
                status: 409, errorCode: 'ECR-PRD-0409', messageKey: 'err.ECR-PRD-0409.streamEnforcementViolations',
                title: 'refused', projectCode: 'PRJ', count: '1', streams: 'FLARE_A',
              },
              409,
            )
          : json({ projectId: 7, level: (body as { level: string }).level });
      }
      if (path.endsWith('/api/v1/projects')) return json({ items: [Project], nextCursor: null, totalCount: 1 });
      return json(null);
    }),
  );
  return sent;
}

async function show(props: Partial<Parameters<typeof StreamEnforcementSection>[0]> = {}): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <StreamEnforcementSection project={Project} canManage {...props} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const section = (): HTMLElement | null => document.querySelector('[data-stream-rules]');
const Enforced = { ...Project, streamEnforcement: 'Enforced' } as ProjectSummary;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('розділ «PI stream rules»', () => {
  it('вимкнені правила: стан і дія ввімкнення', async () => {
    serve();
    await show();

    expect(section()?.getAttribute('data-stream-rules')).toBe('off');
    expect(section()?.textContent).toContain('Off — streams are linked as before');
    expect(screen.getByRole('button', { name: 'Turn on strict rules…' })).toBeDefined();
    expect(screen.queryByRole('button', { name: 'Turn off strict rules…' })).toBeNull();
  });

  it('увімкнені правила: стан і дія вимкнення', async () => {
    serve();
    await show({ project: Enforced });

    expect(section()?.getAttribute('data-stream-rules')).toBe('on');
    expect(screen.getByRole('button', { name: 'Turn off strict rules…' })).toBeDefined();
    expect(screen.queryByRole('button', { name: 'Turn on strict rules…' })).toBeNull();
  });

  it('архівний проєкт — лише читання з поясненням; грант лише на читання — без дії', async () => {
    serve();
    await show({ project: { ...Project, status: 'Archived' } as ProjectSummary });

    expect(document.querySelector('[data-stream-rules-archived]')?.textContent).toBe(
      'The project is archived: its stream rules cannot be changed.',
    );
    expect(screen.queryByRole('button', { name: 'Turn on strict rules…' })).toBeNull();
  });

  it('грант лише на читання — стан видно, дії немає', async () => {
    serve();
    await show({ canManage: false });

    expect(section()?.textContent).toContain('Off — streams are linked as before');
    expect(screen.queryByRole('button', { name: 'Turn on strict rules…' })).toBeNull();
  });

  it('старіший сервер без поля — розділ нічого не малює', async () => {
    serve();
    await show({ project: { ...Project, streamEnforcement: undefined } as unknown as ProjectSummary });

    expect(section()).toBeNull();
  });
});

describe('діалог перемикання правил потоків', () => {
  const primary = (dialog: HTMLElement, name: string): HTMLButtonElement =>
    within(dialog).getByRole('button', { name }) as HTMLButtonElement;

  it('чиста перевірка: без причини «Turn on» вимкнена; збереження шле рівень і обрізану причину', async () => {
    const sent = serve();
    await show();
    fireEvent.click(screen.getByRole('button', { name: 'Turn on strict rules…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Turn on strict stream rules for PRJ?' });

    await waitFor(() =>
      expect(dialog.querySelector('[data-stream-rules-clean]')?.textContent).toBe(
        'No stream link of this project breaks the rule. Strict rules can be turned on.',
      ),
    );
    expect(primary(dialog, 'Turn on').disabled).toBe(true);
    expect(sent.some((call) => call.method === 'PUT')).toBe(false);

    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: '  Order 9  ' } });
    await waitFor(() => expect(primary(dialog, 'Turn on').disabled).toBe(false));
    fireEvent.click(primary(dialog, 'Turn on'));

    await waitFor(() => expect(sent.some((call) => call.method === 'PUT')).toBe(true));
    expect(sent.find((call) => call.method === 'PUT')).toEqual({
      method: 'PUT', path: '/api/v1/projects/7/stream-enforcement', body: { level: 'Enforced', reason: 'Order 9' },
    });
  });

  it('місяці без власника — лише довідка: «Turn on» з причиною доступна', async () => {
    serve({ ownerless: true });
    await show();
    fireEvent.click(screen.getByRole('button', { name: 'Turn on strict rules…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Turn on strict stream rules for PRJ?' });

    await waitFor(() =>
      expect(dialog.querySelector('[data-stream-rules-ownerless]')?.textContent).toBe(
        'For information: months with stored stream rows that do not belong to exactly one project — 2 (rows: 17). This does not prevent turning the rules on.',
      ),
    );
    expect(dialog.querySelector('[data-stream-rules-clean]')).not.toBeNull();
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'Order 9' } });
    await waitFor(() => expect(primary(dialog, 'Turn on').disabled).toBe(false));
  });

  it('порушення: перелік помилкою, «Turn on» вимкнена навіть із причиною', async () => {
    const sent = serve({ violations: true, total: 5 });
    await show();
    fireEvent.click(screen.getByRole('button', { name: 'Turn on strict rules…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Turn on strict stream rules for PRJ?' });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'Order 9' } });

    const blocked = await waitFor(() => {
      const alert = dialog.querySelector('[data-stream-rules-blocked]');
      if (alert === null) throw new Error('переліку ще немає');
      return alert;
    });
    expect(blocked.getAttribute('role')).toBe('alert');
    const items = [...blocked.querySelectorAll('li')].map((li) => li.textContent);
    expect(items).toEqual([
      `Stream FLARE_A: dates overlap with project KSH_2026 (${day(2026, 1, 1)} – ${day(2026, 12, 31)})`,
      'Stream TOX_B: project AKT_2027 is in another time zone (Asia/Aqtobe)',
      'Stream SECRET_C: conflicts with a project you have no access to',
      'and 2 more',
    ]);

    expect(primary(dialog, 'Turn on').disabled).toBe(true);
    fireEvent.click(primary(dialog, 'Turn on'));
    expect(sent.some((call) => call.method === 'PUT')).toBe(false);
  });

  it('вимкнення: без перевірки, лише причина; шле Legacy', async () => {
    const sent = serve();
    await show({ project: Enforced });
    fireEvent.click(screen.getByRole('button', { name: 'Turn off strict rules…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Turn off strict stream rules for PRJ?' });

    expect(dialog.querySelector('[data-stream-rules-check]')).toBeNull();
    expect(primary(dialog, 'Turn off').disabled).toBe(true);

    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'Rollback' } });
    await waitFor(() => expect(primary(dialog, 'Turn off').disabled).toBe(false));
    fireEvent.click(primary(dialog, 'Turn off'));

    await waitFor(() => expect(sent.some((call) => call.method === 'PUT')).toBe(true));
    expect(sent).toEqual([
      { method: 'PUT', path: '/api/v1/projects/7/stream-enforcement', body: { level: 'Legacy', reason: 'Rollback' } },
    ]);
  });

  it('відмова сервера лишається в діалозі з текстом каталогу', async () => {
    serve({ refuse: true });
    await show();
    fireEvent.click(screen.getByRole('button', { name: 'Turn on strict rules…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Turn on strict stream rules for PRJ?' });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'Order 9' } });
    await waitFor(() => expect(primary(dialog, 'Turn on').disabled).toBe(false));
    fireEvent.click(primary(dialog, 'Turn on'));

    await waitFor(() =>
      expect(dialog.textContent).toContain(
        'Strict stream rules cannot be turned on for project "PRJ": 1 stream links break the rule "one stream — one facility" (FLARE_A). Fix the links first.',
      ),
    );
    expect(screen.getByRole('dialog', { name: 'Turn on strict stream rules for PRJ?' })).toBeDefined();
  });
});
