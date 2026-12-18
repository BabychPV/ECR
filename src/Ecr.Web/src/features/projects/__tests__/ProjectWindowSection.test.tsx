import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { PeriodCalendarDto } from '@/api/types';
import type { ProjectSummary } from '@/features/projects/projectYear';
import { ProjectWindowSection } from '@/features/projects/ProjectWindowSection';
import { formatDate } from '@/shared/format';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (етап 2, клієнт): розділ «Project window» налаштувань проєкту — рік, зміщення («As in the system: N» /
 * власне), останній день вікна, власник; «Change window…» — з ОБОВ'ЯЗКОВОЮ причиною і переглядом наслідків із сервера;
 * шаблон, ширший за нове вікно, вимикає «Save»; архівний проєкт — лише читання. «System default…» (глобальне
 * `Project.Manage`, рішення 13.12) — число системи, автоповернення, причина й перегляд. Тексти — справжній en-каталог.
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
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

const day = (y: number, m: number, d: number): string =>
  formatDate(new Date(Date.UTC(y, m - 1, d)), { dateStyle: 'medium', timeZone: 'UTC' });

const Project = {
  id: 7, code: 'PRJ', status: 'Active', periodKind: 'Monthly', timeZoneId: 'Asia/Atyrau',
  windowOffsetDays: null, effectiveWindowOffsetDays: 45, windowOffsetSource: 'System',
  // 15.02.2027 00:00 в Атирау — виключна межа; останній день вікна 14 лютого.
  windowEndsAtUtc: '2027-02-14T19:00:00Z', ownerUserId: 3, ownerDisplayName: 'Aigerim S.',
} as unknown as ProjectSummary;

const Calendar = {
  projectId: 7, periodKind: 'Monthly', timeZoneId: 'Asia/Atyrau',
  policy: { id: 1, code: 'STD', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 },
  periods: [
    { id: 1, periodKey: 202601, startsAt: '2026-01-01T00:00:00+05:00', periodEnd: '2026-01-31' },
    { id: 12, periodKey: 202612, startsAt: '2026-12-01T00:00:00+05:00', periodEnd: '2026-12-31' },
  ],
} as unknown as PeriodCalendarDto;

const view = (own: number | null, days: number, lastDay: string): unknown => ({
  windowOffsetDays: own, effectiveWindowOffsetDays: days, windowOffsetSource: own === null ? 'System' : 'Project', windowLastDay: lastDay,
});

/** Перегляд зміни вікна проєкту: 10 днів — вікно до 10 січня, жовтень закривається, шаблон WAT зсувається. */
function projectPreview(offsetDays: number | null, wider: boolean): unknown {
  const own = offsetDays !== null;
  return {
    current: view(null, 45, '2027-02-14'),
    proposed: own ? view(offsetDays, offsetDays, '2027-01-10') : view(null, 45, '2027-02-14'),
    periods: own ? [{ periodKey: 202610, before: 'Grace', after: 'Closed' }] : [],
    templates: own
      ? [{ projectTemplateId: 12, templateCode: 'WAT', ruleKind: 'WholeWindowAll', endsAtBeforeUtc: '2027-02-14T19:00:00Z', endsAtAfterUtc: '2027-01-10T19:00:00Z' }]
      : [],
    widerTemplates: wider ? [{ projectTemplateId: 13, templateCode: 'LAND', windowOffsetDays: 30 }] : [],
  };
}

const Settings = { offsetDays: 45, yearEndAutoReopen: true, minOffsetDays: 0, maxOffsetDays: 3660 };

function serve(options: { readonly wider?: boolean; readonly blocking?: boolean } = {}): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = String(init?.method ?? 'GET');
      const body = init?.body === undefined || init.body === null ? null : (JSON.parse(String(init.body)) as { offsetDays?: number | null });

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (method !== 'GET') sent.push({ method, path, body });

      if (path.endsWith('/projects/7/window/preview')) return json(projectPreview(body?.offsetDays ?? null, options.wider === true));
      if (path.endsWith('/projects/7/window')) return json({ window: view(10, 10, '2027-01-10') });
      if (path.endsWith('/projects/7/owner')) return json({ projectId: 7, ownerUserId: 9, ownerDisplayName: 'me' });
      if (path.endsWith('/settings/project-window/preview')) {
        return json({
          current: Settings,
          moving: [{ projectId: 7, code: 'PRJ', windowEndsAtBeforeUtc: '2027-02-14T19:00:00Z', windowEndsAtAfterUtc: '2027-03-01T19:00:00Z' }],
          frozen: [{ projectId: 5, code: 'OLD_2025', windowEndsAtBeforeUtc: '2026-02-15T00:00:00Z', windowEndsAtAfterUtc: '2026-02-15T00:00:00Z' }],
          blocking: options.blocking === true
            ? [{ projectId: 8, projectCode: 'KSH', projectTemplateId: 31, templateId: 4, templateCode: 'WAT', windowOffsetDays: 90 }]
            : [],
        });
      }
      if (path.endsWith('/settings/project-window')) {
        return json(method === 'GET' ? Settings : { current: { ...Settings, offsetDays: 60 }, moving: [], frozen: [], blocking: [] });
      }
      if (path.endsWith('/api/v1/projects')) return json({ items: [Project], nextCursor: null, totalCount: 1 });
      return json(null);
    }),
  );
  return sent;
}

async function show(props: Partial<Parameters<typeof ProjectWindowSection>[0]> = {}): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <ProjectWindowSection
          project={Project}
          calendar={Calendar}
          canManage
          me={{ userId: 9, userName: 'me' }}
          canListUsers={false}
          {...props}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

// ✎ project-general-ui: розділ тепер — рядки вкладки (без власного кореня), тож дивимось на всю сторінку тесту.
const section = (): HTMLElement => document.body;
const save = (dialog: HTMLElement): HTMLButtonElement => within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('розділ «Project window»', () => {
  it('показує рік, зміщення «як у системі», останній день вікна датою майданчика і власника', async () => {
    serve();
    await show();

    const text = section().textContent ?? '';
    expect(text).toContain(`${day(2026, 1, 1)} – ${day(2026, 12, 31)}`);
    expect(text).toContain('As in the system: 45 days');
    expect(text).toContain(day(2027, 2, 14));
    expect(text).toContain('Aigerim S.');
    expect(screen.getByRole('button', { name: 'Change window…' })).toBeDefined();
    expect(screen.getByRole('button', { name: 'Change owner…' })).toBeDefined();
    // Системне типове — лише глобальному `Project.Manage`.
    expect(screen.queryByRole('button', { name: 'System default…' })).toBeNull();
  });

  it('власне число проєкту і проєкт без власника', async () => {
    serve();
    await show({
      project: { ...Project, windowOffsetDays: 90, effectiveWindowOffsetDays: 90, windowOffsetSource: 'Project', ownerUserId: null, ownerDisplayName: null } as ProjectSummary,
    });

    expect(section().textContent).toContain('Own: 90 days');
    expect(section().textContent).toContain('Not assigned');
  });

  it('архівний проєкт — лише читання з поясненням; без права — без дій', async () => {
    serve();
    await show({ project: { ...Project, status: 'Archived' } as ProjectSummary });

    expect(document.querySelector('[data-project-window-archived]')?.textContent).toBe(
      'The project is archived: its window, template rules and owner cannot be changed.',
    );
    expect(screen.queryByRole('button', { name: 'Change window…' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Change owner…' })).toBeNull();
  });

  it('грант лише на читання — дій немає', async () => {
    serve();
    await show({ canManage: false });

    expect(section().textContent).toContain('As in the system: 45 days');
    expect(screen.queryByRole('button', { name: 'Change window…' })).toBeNull();
  });
});

describe('діалог «Change window…»', () => {
  async function open(): Promise<HTMLElement> {
    fireEvent.click(screen.getByRole('button', { name: 'Change window…' }));
    return screen.findByRole('dialog', { name: 'Project window: PRJ' });
  }

  it('перегляд наслідків із сервера; без причини «Save» вимкнена; збереження шле число й причину', async () => {
    const sent = serve();
    await show();
    const dialog = await open();

    // Нічого не змінено — зберігати нема чого.
    expect(save(dialog).disabled).toBe(true);
    await waitFor(() => expect(dialog.querySelector('[data-window-preview-end]')?.textContent).toBe(`The last day of the window stays ${day(2027, 2, 14)}.`));

    fireEvent.click(within(dialog).getByRole('radio', { name: 'Own number of days' }));
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Days after the project year ends' }), { target: { value: '10' } });

    await waitFor(() =>
      expect(dialog.querySelector('[data-window-preview-end]')?.textContent).toBe(
        `Last day of the window: ${day(2027, 2, 14)} → ${day(2027, 1, 10)}`,
      ),
    );
    expect(dialog.querySelector('[data-window-preview-periods]')?.textContent).toBe('October 2026: Late (flagged) → Locked');
    expect(dialog.querySelector('[data-window-preview-templates]')?.textContent).toBe(
      `WAT (Whole window: all data): ${day(2027, 2, 14)} → ${day(2027, 1, 10)}`,
    );
    expect(sent.filter((call) => call.path.endsWith('/window/preview')).at(-1)?.body).toEqual({ offsetDays: 10 });

    // Причина обов'язкова.
    expect(save(dialog).disabled).toBe(true);
    expect(sent.some((call) => call.method === 'PUT')).toBe(false);

    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: '  Order 7  ' } });
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent.some((call) => call.method === 'PUT')).toBe(true));
    expect(sent.find((call) => call.method === 'PUT')).toEqual({
      method: 'PUT', path: '/api/v1/projects/7/window', body: { offsetDays: 10, reason: 'Order 7' },
    });
  });

  it('шаблон із ширшим вікном: перелік помилкою, «Save» вимкнена навіть із причиною', async () => {
    const sent = serve({ wider: true });
    await show();
    const dialog = await open();

    fireEvent.click(within(dialog).getByRole('radio', { name: 'Own number of days' }));
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Days after the project year ends' }), { target: { value: '10' } });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'Order 7' } });

    const blocked = await waitFor(() => {
      const alert = dialog.querySelector('[data-window-preview-blocked]');
      if (alert === null) throw new Error('переліку ще немає');
      return alert;
    });
    expect(blocked.getAttribute('role')).toBe('alert');
    expect(blocked.textContent).toContain('Some templates have a wider window');
    expect(blocked.textContent).toContain('LAND: 30 days');
    expect(save(dialog).disabled).toBe(true);
    fireEvent.click(save(dialog));
    expect(sent.some((call) => call.method === 'PUT')).toBe(false);
  });
});

describe('діалог «Change owner…»', () => {
  it('без переліку людей — лише «я»; збереження шле userId', async () => {
    const sent = serve();
    await show();

    fireEvent.click(screen.getByRole('button', { name: 'Change owner…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Project owner: PRJ' });
    expect(within(dialog).getByText(/You can assign yourself or clear the owner/)).toBeDefined();

    fireEvent.click(within(dialog).getByRole('textbox', { name: 'Owner' }));
    fireEvent.click(await screen.findByRole('option', { name: 'me (me)' }));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent.some((call) => call.method === 'PUT')).toBe(true));
    expect(sent.find((call) => call.method === 'PUT')).toEqual({ method: 'PUT', path: '/api/v1/projects/7/owner', body: { userId: 9 } });
  });
});

describe('діалог «System default…» (глобальне Project.Manage)', () => {
  async function open(): Promise<HTMLElement> {
    fireEvent.click(screen.getByRole('button', { name: 'System default…' }));
    const dialog = await screen.findByRole('dialog', { name: 'System default for project windows' });
    await waitFor(() => expect(within(dialog).getByRole('textbox', { name: 'Days after the project year ends' })).toHaveProperty('value', '45'));
    return dialog;
  }

  it('дія не залежить від гранта на проєкт і архівності', async () => {
    serve();
    await show({ canManage: false, canManageDefault: true, project: { ...Project, status: 'Archived' } as ProjectSummary });

    expect(screen.getByRole('button', { name: 'System default…' })).toBeDefined();
  });

  it('перегляд: проєкти, що зсунуться, і ті, що збережуть вікно; збереження шле число й причину, перемикач — null', async () => {
    const sent = serve();
    await show({ canManageDefault: true });
    const dialog = await open();

    expect(within(dialog).getByText('A whole number from 0 to 3660.')).toBeDefined();
    expect(save(dialog).disabled).toBe(true);

    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Days after the project year ends' }), { target: { value: '60' } });
    await waitFor(() =>
      expect(dialog.querySelector('[data-window-default-moving]')?.textContent).toBe(`PRJ: ${day(2027, 2, 14)} → ${day(2027, 3, 1)}`),
    );
    // Проєкту OLD_2025 у переліку проєктів немає — його дата показана за UTC.
    expect(dialog.querySelector('[data-window-default-frozen]')?.textContent).toBe(`OLD_2025: until ${day(2026, 2, 14)}`);
    expect(sent.filter((call) => call.path.endsWith('/project-window/preview')).at(-1)?.body).toEqual({ offsetDays: 60 });

    expect(save(dialog).disabled).toBe(true);
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'Order 12' } });
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent.some((call) => call.method === 'PUT')).toBe(true));
    expect(sent.find((call) => call.method === 'PUT')).toEqual({
      method: 'PUT', path: '/api/v1/settings/project-window', body: { offsetDays: 60, reason: 'Order 12', yearEndAutoReopen: null },
    });
  });

  it('лише перемикач автоповернення: число те саме, перемикач іде значенням', async () => {
    const sent = serve();
    await show({ canManageDefault: true });
    const dialog = await open();

    fireEvent.click(within(dialog).getByRole('switch', { name: /^Reopen closed months automatically after the year ends/ }));
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'Order 13' } });
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent.some((call) => call.method === 'PUT')).toBe(true));
    expect(sent.find((call) => call.method === 'PUT')?.body).toEqual({ offsetDays: 45, reason: 'Order 13', yearEndAutoReopen: false });
  });

  it('шаблон, ширший за нове вікно свого проєкту, вимикає «Save»; число поза межами — теж', async () => {
    const sent = serve({ blocking: true });
    await show({ canManageDefault: true });
    const dialog = await open();

    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Days after the project year ends' }), { target: { value: '60' } });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'Order 12' } });
    await waitFor(() => expect(dialog.querySelector('[data-window-default-blocked]')?.textContent).toContain('KSH, WAT: 90 days'));
    expect(save(dialog).disabled).toBe(true);

    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Days after the project year ends' }), { target: { value: '4000' } });
    await waitFor(() => expect(dialog.querySelector('[data-window-default-preview-pending]')?.textContent).toBe('A whole number from 0 to 3660.'));
    expect(save(dialog).disabled).toBe(true);
    fireEvent.click(save(dialog));
    expect(sent.some((call) => call.method === 'PUT')).toBe(false);
  });
});
