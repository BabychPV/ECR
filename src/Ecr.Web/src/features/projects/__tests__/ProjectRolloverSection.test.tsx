import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ProjectSummary } from '@/features/projects/projectYear';
import { ProjectRolloverSection } from '@/features/projects/ProjectRolloverSection';
import type { ProjectRolloverView } from '@/features/projects/rolloverApi';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (етап 5, §8.5): розділ «Next-year project» налаштувань проєкту — перемикач і N на проєкті («як у
 * системі» / власне), зміна діалогом (`PUT …/rollover/settings`); системні типові (головний перемикач з попередженням,
 * N і K) — лише глобальному `Project.Manage`. Тексти — справжній en-каталог.
 *
 * ⛔ Мутації (локально): у `ProjectRolloverSection` показати дію проєкту без `canManage` — червоний «лише системні
 * типові»; у діалозі слати `leadDays` при «As in the system» — червоний «повернення до системи шле null».
 *
 * ✎ 15.12: отримувачі сповіщень (`RolloverRecipientsEditor`) — у розділі для проєкту (`…/projects/7/rollover/recipients`)
 * і в діалозі системних типових (`…/settings/project-rollover/recipients`); без права проєкту / в архіві — немає.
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

const Project = { id: 7, code: 'PRJ', status: 'Active', periodKind: 'Monthly', timeZoneId: 'Asia/Atyrau' } as unknown as ProjectSummary;

const View: ProjectRolloverView = {
  projectId: 7,
  predecessor: null,
  successor: null,
  status: null,
  targetYear: 2027,
  createdAutomatically: false,
  createdAt: null,
  activatedAt: null,
  message: null,
  rolloverEnabled: null,
  rolloverLeadDays: null,
  eligible: true,
  suggestedCode: 'PRJ_2027',
  canCreate: true,
  effectiveRolloverEnabled: true,
  effectiveRolloverLeadDays: 60,
  activationWarnings: [],
};

const Defaults = { enabled: true, leadDays: 60, reminderDays: 14, minDays: 1, maxDays: 366 };

/** Перелік отримувачів: проєкту (власник) або системні (порожньо). */
const Recipients = (projectId: number | null): unknown => ({
  projectId,
  recipients: [],
  effectiveSource: projectId === null ? null : 'Owner',
  effective: projectId === null ? [] : [{ userId: 5, displayName: 'Owner Person', email: true, myTasks: true, hasEmail: true }],
  mailConfigured: true,
});

const recipientsReads = (reads: string[]): string[] => reads.filter((path) => path.endsWith('/recipients'));

function serve(
  view: ProjectRolloverView,
  options: { readonly refuse?: boolean; readonly systemRecipients?: unknown } = {},
): { sent: Sent[]; reads: string[] } {
  const sent: Sent[] = [];
  const reads: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = String(init?.method ?? 'GET');
      const body = init?.body === undefined || init.body === null ? null : (JSON.parse(String(init.body)) as Record<string, unknown>);

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (method !== 'GET') sent.push({ method, path, body });
      else reads.push(path);

      if (path.endsWith('/projects/7/rollover/settings')) {
        if (options.refuse === true) {
          return json(
            { status: 422, errorCode: 'ECR-REQ-0422', messageKey: 'err.ECR-REQ-0422.rolloverDaysOutOfRange', title: 'refused', min: '1', max: '366' },
            422,
          );
        }
        return json({ ...view, rolloverEnabled: body?.['enabled'] ?? null, rolloverLeadDays: body?.['leadDays'] ?? null });
      }
      if (path.endsWith('/projects/7/rollover')) return json(view);
      if (path.endsWith('/projects/7/rollover/recipients')) return json(Recipients(7));
      if (path.endsWith('/settings/project-rollover/recipients')) return json(options.systemRecipients ?? Recipients(null));
      if (path.endsWith('/api/v1/me')) return json({ permissions: ['Project.Manage'] });
      if (path.endsWith('/roles/approvers')) return json([]);
      if (path.endsWith('/settings/project-rollover')) return json(method === 'GET' ? Defaults : { ...Defaults, ...body });
      return json(null);
    }),
  );
  return { sent, reads };
}

async function show(props: Partial<Parameters<typeof ProjectRolloverSection>[0]> = {}): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <ProjectRolloverSection project={Project} canManage {...props} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const section = (): HTMLElement | null => document.querySelector('[data-project-rollover]');
const save = (dialog: HTMLElement): HTMLButtonElement => within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('розділ «Next-year project» налаштувань проєкту', () => {
  it('показ: «як у системі» з чинними значеннями; дія проєкту є, системних типових без глобального права немає', async () => {
    serve(View);
    await show();

    await screen.findByRole('button', { name: 'Change year rollover…' });
    const text = section()?.textContent ?? '';
    expect(text).toContain('As in the system: on');
    expect(text).toContain('As in the system: 60 days');
    expect(screen.queryByRole('button', { name: 'Year rollover system defaults…' })).toBeNull();
  });

  it('показ: власні значення проєкту і проєкт не на один рік', async () => {
    serve({ ...View, rolloverEnabled: false, rolloverLeadDays: 30, effectiveRolloverEnabled: false, effectiveRolloverLeadDays: 30, eligible: false });
    await show();

    await waitFor(() => expect(section()?.textContent).toContain('Own: off'));
    expect(section()?.textContent).toContain('Own: 30 days');
    expect(section()?.querySelector('[data-rollover-settings-not-eligible]')).not.toBeNull();
  });

  it('права: без жодного права розділу немає і стан не читається; лише глобальне — тільки системні типові', async () => {
    const { reads } = serve(View);
    await show({ canManage: false, canManageDefault: false });
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(section()).toBeNull();
    expect(reads.filter((path) => path.endsWith('/rollover'))).toEqual([]);
  });

  it('права: лише глобальне Project.Manage — дія системних типових без налаштувань проєкту', async () => {
    const { reads } = serve(View);
    await show({ canManage: false, canManageDefault: true });

    await screen.findByRole('button', { name: 'Year rollover system defaults…' });
    expect(screen.queryByRole('button', { name: 'Change year rollover…' })).toBeNull();
    expect(reads.filter((path) => path.endsWith('/rollover'))).toEqual([]);
    // Отримувачів проєкту без права в проєкті немає (і не читаються).
    expect(document.querySelector('[data-project-rollover-recipients-row]')).toBeNull();
    expect(recipientsReads(reads)).toEqual([]);
  });

  it('отримувачі проєкту: рядок читає перелік проєкту і показує, хто отримає зараз; редактор — у діалозі', async () => {
    const { reads } = serve(View);
    await show();

    await waitFor(() =>
      expect(document.querySelector('[data-project-rollover-recipients-row]')?.textContent).toContain('Owner Person'),
    );
    expect(recipientsReads(reads)).toEqual(['/api/v1/projects/7/rollover/recipients']);

    fireEvent.click(screen.getByRole('button', { name: 'Edit rollover recipients…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Rollover recipients' });
    await waitFor(() =>
      expect(dialog.querySelector('[data-project-rollover-recipients] [data-rollover-effective="Owner"]')?.textContent).toContain(
        'Owner Person',
      ),
    );
    expect(within(dialog).getByRole('heading', { name: 'Year rollover notifications' })).toBeTruthy();
  });

  it('архівний проєкт — значення видно, дії зміни і редактора отримувачів немає', async () => {
    const { reads } = serve(View);
    await show({ project: { ...Project, status: 'Archived' } as ProjectSummary });

    await waitFor(() => expect(section()?.textContent).toContain('As in the system: 60 days'));
    expect(screen.queryByRole('button', { name: 'Change year rollover…' })).toBeNull();
    expect(document.querySelector('[data-project-rollover-recipients-row]')).toBeNull();
    expect(recipientsReads(reads)).toEqual([]);
  });

  it('дія: власне N і вимкнення на проєкті; без змін — Save вимкнена з причиною', async () => {
    const { sent } = serve(View);
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Change year rollover…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Year rollover: PRJ' });
    expect(save(dialog).disabled).toBe(true);
    expect(dialog.querySelector('[data-disabled-reason]')).not.toBeNull();

    fireEvent.click(within(dialog).getByRole('radio', { name: 'Off for this project' }));
    fireEvent.click(within(dialog).getAllByRole('radio', { name: 'Own number of days' })[0] as HTMLElement);
    const days = within(dialog).getByRole('textbox', { name: 'Own number of days' });
    fireEvent.change(days, { target: { value: '400' } });
    await waitFor(() => expect(save(dialog).disabled).toBe(true));
    fireEvent.change(days, { target: { value: '45' } });
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]).toEqual({ method: 'PUT', path: '/api/v1/projects/7/rollover/settings', body: { enabled: false, leadDays: 45 } });
    await waitFor(() => expect(section()?.textContent).toContain('Own: 45 days'));
  });

  it('дія: повернення до системи шле null', async () => {
    const { sent } = serve({ ...View, rolloverEnabled: true, rolloverLeadDays: 20 });
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Change year rollover…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Year rollover: PRJ' });
    for (const radio of within(dialog).getAllByRole('radio', { name: 'As in the system' })) fireEvent.click(radio);
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]?.body).toEqual({ enabled: null, leadDays: null });
  });

  it('помилка: відмова сервера лишається в діалозі', async () => {
    serve(View, { refuse: true });
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Change year rollover…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Year rollover: PRJ' });
    fireEvent.click(within(dialog).getByRole('radio', { name: 'Off for this project' }));
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    const alert = await within(dialog).findByRole('alert');
    expect(alert.textContent).toContain('ECR-REQ-0422');
  });

  it('системні типові: попередження про всі проєкти, N і K, PUT з усіма трьома', async () => {
    const { sent } = serve(View);
    await show({ canManageDefault: true });

    fireEvent.click(await screen.findByRole('button', { name: 'Year rollover system defaults…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Year rollover: system defaults' });
    expect(dialog.querySelector('[data-rollover-defaults-warning]')?.textContent).toContain(
      'This switch applies to all projects that follow the system setting',
    );

    const lead = within(dialog).getByRole('textbox', { name: /Create the draft this many days/ }) as HTMLInputElement;
    await waitFor(() => expect(lead.value).toBe('60'));
    expect(save(dialog).disabled).toBe(true);

    fireEvent.click(within(dialog).getByRole('switch', { name: 'Create next-year drafts automatically' }));
    fireEvent.change(within(dialog).getByRole('textbox', { name: /Reminder, days before 1 January/ }), { target: { value: '7' } });
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]).toEqual({
      method: 'PUT', path: '/api/v1/settings/project-rollover', body: { enabled: false, leadDays: 60, reminderDays: 7 },
    });
  });

  it('системні типові: незбережена зміна отримувачів — закриття діалогу питає підтвердження', async () => {
    serve(View, {
      systemRecipients: {
        projectId: null,
        recipients: [{ userId: null, roleId: 3, name: 'ECOLOGIST', email: true, myTasks: true, isActive: true, hasEmail: null }],
        effectiveSource: null,
        effective: [],
        mailConfigured: true,
      },
    });
    await show({ canManage: false, canManageDefault: true });

    fireEvent.click(await screen.findByRole('button', { name: 'Year rollover system defaults…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Year rollover: system defaults' });
    const row = await waitFor(() => {
      const found = dialog.querySelector<HTMLElement>('[data-rollover-recipient="r3"]');
      expect(found).not.toBeNull();
      return found as HTMLElement;
    });
    fireEvent.click(within(row).getByRole('button'));
    await waitFor(() => expect(dialog.querySelector('[data-rollover-recipient="r3"]')).toBeNull());

    fireEvent.keyDown(dialog, { key: 'Escape' });
    expect(await screen.findByTestId('dialog-discard')).toBeTruthy();
    expect(screen.getByRole('dialog', { name: 'Year rollover: system defaults' })).toBeTruthy();
  });

  it('системні типові: у діалозі — редактор системних отримувачів (без «хто отримає зараз»), окремо від Save діалогу', async () => {
    const { reads } = serve(View);
    await show({ canManage: false, canManageDefault: true });

    fireEvent.click(await screen.findByRole('button', { name: 'Year rollover system defaults…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Year rollover: system defaults' });
    await waitFor(() =>
      expect(dialog.querySelector('[data-rollover-defaults-recipients] [data-rollover-recipients="empty"]')?.textContent).toBe(
        'No system defaults: the project owner is notified.',
      ),
    );
    expect(dialog.querySelector('[data-rollover-effective]')).toBeNull();
    expect(within(dialog).getByRole('button', { name: 'Save recipients' })).toBeTruthy();
    expect(recipientsReads(reads)).toEqual(['/api/v1/settings/project-rollover/recipients']);
  });
});
