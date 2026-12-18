import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ProjectSummary } from '@/features/projects/projectYear';
import { ArchiveSettingsRow } from '@/features/projects/ArchiveSettingsRow';
import { ProjectRolloverSection } from '@/features/projects/ProjectRolloverSection';
import type { ArchiveTransferPreviewView, ProjectArchiveSettingsView } from '@/features/projects/archive/archiveSettingsApi';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (етап 7, порція 2, P1): «Archive settings…» поруч із системними типовими переходу року — лише
 * глобальному `Project.Manage`; діалог показує значення сервера (без рядків: обидва увімкнені — рішення власника
 * 15.12), попередження «на всі проєкти» і шле лише змінене (`null` — не змінювати). Тексти — справжній en-каталог.
 *
 * ⛔ Мутації (локально): у `ArchiveSettingsDialog` слати обидва значення завжди — червоний «шле лише змінене»;
 * показати кнопку без `canManageDefault` — червоний «права».
 * ✎ archive-tails: розділ «що буде перенесено найближчої ночі» — рік → коди проєктів, порожній стан, пояснення за
 * вимкненого перенесення; читається лише відкритим діалогом. Мутація (локально): пояснення «вимкнено» без перевірки
 * `transferEnabled` — червоний «рік → коди».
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

const RolloverView = {
  projectId: 7, predecessor: null, successor: null, status: null, targetYear: 2027, createdAutomatically: false,
  createdAt: null, activatedAt: null, message: null, rolloverEnabled: null, rolloverLeadDays: null, eligible: true,
  suggestedCode: 'PRJ_2027', canCreate: true, effectiveRolloverEnabled: true, effectiveRolloverLeadDays: 60,
  activationWarnings: [],
};

/** Рядків налаштувань немає — так їх показує сервер. */
const Defaults: ProjectArchiveSettingsView = { autoMark: true, transferEnabled: true };

/** Найближчої ночі нічого не переїде. */
const NoTransfer: ArchiveTransferPreviewView = { transferEnabled: true, years: [], blocked: [] };

function serve(
  current: ProjectArchiveSettingsView,
  options: { readonly refuse?: boolean; readonly preview?: ArchiveTransferPreviewView } = {},
): { sent: Sent[]; reads: string[] } {
  const sent: Sent[] = [];
  const reads: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = String(init?.method ?? 'GET');
      const body =
        init?.body === undefined || init.body === null ? null : (JSON.parse(String(init.body)) as Record<string, boolean | null>);

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (method !== 'GET') sent.push({ method, path, body });
      else reads.push(path);

      if (path.endsWith('/settings/project-archive/transfer-preview')) return json(options.preview ?? NoTransfer);
      if (path.endsWith('/settings/project-archive')) {
        if (method === 'GET') return json(current);
        if (options.refuse === true) {
          return json({ status: 403, errorCode: 'ECR-AUTH-0403', title: 'refused' }, 403);
        }
        return json({
          autoMark: body?.['autoMark'] ?? current.autoMark,
          transferEnabled: body?.['transferEnabled'] ?? current.transferEnabled,
        });
      }
      if (path.endsWith('/projects/7/rollover')) return json(RolloverView);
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
        <ProjectRolloverSection project={Project} canManage={false} canManageDefault {...props} />
          {/* ✎ project-general-ui: «Archive settings…» — рядок групи «Time zone and archive»; сторінка показує його за глобальним `Project.Manage`. */}
          {(props.canManageDefault ?? true) && <ArchiveSettingsRow />}
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const save = (dialog: HTMLElement): HTMLButtonElement => within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement;

async function openDialog(): Promise<HTMLElement> {
  fireEvent.click(await screen.findByRole('button', { name: 'Archive settings…' }));
  return screen.findByRole('dialog', { name: 'Archive settings' });
}

const autoMarkSwitch = (dialog: HTMLElement): HTMLInputElement =>
  within(dialog).getByRole('switch', { name: /Mark projects archived automatically/ }) as HTMLInputElement;
const transferSwitch = (dialog: HTMLElement): HTMLInputElement =>
  within(dialog).getByRole('switch', { name: /Move archived years to the archive at night/ }) as HTMLInputElement;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('системні перемикачі архіву', () => {
  it('права: без глобального Project.Manage дії немає і налаштування не читаються', async () => {
    const { reads } = serve(Defaults);
    await show({ canManage: false, canManageDefault: false });
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(screen.queryByRole('button', { name: 'Archive settings…' })).toBeNull();
    expect(reads.filter((path) => path.endsWith('/settings/project-archive'))).toEqual([]);
  });

  it('права: Project.Manage лише з грантом на проєкт (без глобального) — налаштування проєкту є, дії архіву немає', async () => {
    serve(Defaults);
    await show({ canManage: true, canManageDefault: false });

    await screen.findByRole('button', { name: 'Change year rollover…' });
    expect(screen.queryByRole('button', { name: 'Archive settings…' })).toBeNull();
  });

  it('значення сервера без рядків: автопозначка й перенесення увімкнені; попередження про всі проєкти; без змін — Save вимкнена', async () => {
    const { reads } = serve(Defaults);
    await show();
    expect(reads.filter((path) => path.endsWith('/settings/project-archive'))).toEqual([]);

    const dialog = await openDialog();
    await waitFor(() => expect(transferSwitch(dialog).checked).toBe(true));
    expect(autoMarkSwitch(dialog).checked).toBe(true);
    expect(dialog.querySelector('[data-archive-settings-warning]')?.textContent).toContain('apply to all projects');
    expect(dialog.querySelector('[data-archive-transfer-off]')).toBeNull();
    expect(save(dialog).disabled).toBe(true);
    expect(dialog.querySelector('[data-disabled-reason]')).not.toBeNull();
  });

  it('шле лише змінене: вимкнення автопозначки не чіпає перенесення (null)', async () => {
    const { sent } = serve(Defaults);
    await show();

    const dialog = await openDialog();
    await waitFor(() => expect(transferSwitch(dialog).checked).toBe(true));
    fireEvent.click(autoMarkSwitch(dialog));
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]).toEqual({ method: 'PUT', path: '/api/v1/settings/project-archive', body: { autoMark: false, transferEnabled: null } });
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Archive settings' })).toBeNull());
  });

  it('вимкнення перенесення: пояснення, що роки лишаються в робочому сховищі; шле transferEnabled=false', async () => {
    const { sent } = serve({ autoMark: true, transferEnabled: true });
    await show();

    const dialog = await openDialog();
    await waitFor(() => expect(autoMarkSwitch(dialog).checked).toBe(true));
    fireEvent.click(transferSwitch(dialog));
    expect(dialog.querySelector('[data-archive-transfer-off]')).not.toBeNull();
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]?.body).toEqual({ autoMark: null, transferEnabled: false });
  });

  it('повернення до збереженого — знову «без змін»', async () => {
    serve(Defaults);
    await show();

    const dialog = await openDialog();
    await waitFor(() => expect(transferSwitch(dialog).checked).toBe(true));
    fireEvent.click(transferSwitch(dialog));
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(transferSwitch(dialog));
    await waitFor(() => expect(save(dialog).disabled).toBe(true));
  });

  it('помилка: відмова сервера лишається в діалозі', async () => {
    serve(Defaults, { refuse: true });
    await show();

    const dialog = await openDialog();
    await waitFor(() => expect(transferSwitch(dialog).checked).toBe(true));
    fireEvent.click(autoMarkSwitch(dialog));
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() =>
      expect(within(dialog).getAllByRole('alert').some((alert) => alert.textContent?.includes('ECR-AUTH-0403'))).toBe(true),
    );
    expect(screen.getByRole('dialog', { name: 'Archive settings' })).toBe(dialog);
  });

  it('перегляд перенесення: читається лише відкритим діалогом; рік → коди проєктів', async () => {
    const { reads } = serve(Defaults, {
      preview: {
        transferEnabled: true,
        years: [
          { year: 2024, projects: [{ projectId: 3, code: 'LAND2024' }, { projectId: 4, code: 'AIR2024' }] },
          { year: 2025, projects: [{ projectId: 5, code: 'LAND2025' }] },
        ],
        blocked: [],
      },
    });
    await show();
    await screen.findByRole('button', { name: 'Archive settings…' });
    expect(reads.filter((path) => path.endsWith('/transfer-preview'))).toEqual([]);

    const dialog = await openDialog();
    const section = dialog.querySelector('[data-archive-transfer-preview]');
    expect(section?.textContent).toContain('What moves to the archive tonight');
    await waitFor(() => expect(dialog.querySelector('[data-archive-transfer-preview-year="2024"]')).not.toBeNull());
    expect(dialog.querySelector('[data-archive-transfer-preview-year="2024"]')?.textContent).toBe('Year 2024: LAND2024, AIR2024');
    expect(dialog.querySelector('[data-archive-transfer-preview-year="2025"]')?.textContent).toBe('Year 2025: LAND2025');
    expect(dialog.querySelector('[data-archive-transfer-preview-empty]')).toBeNull();
    expect(dialog.querySelector('[data-archive-transfer-preview-off]')).toBeNull();
    expect(reads.filter((path) => path.endsWith('/transfer-preview')).length).toBeGreaterThanOrEqual(1);
  });

  it('перегляд перенесення: нічого не готово — рядок порожнього стану', async () => {
    serve(Defaults);
    await show();

    const dialog = await openDialog();
    await waitFor(() => expect(dialog.querySelector('[data-archive-transfer-preview-empty]')).not.toBeNull());
    expect(dialog.querySelector('[data-archive-transfer-preview-empty]')?.textContent).toBe('Nothing: no year is ready to be moved yet.');
    expect(dialog.querySelector('[data-archive-transfer-preview-year]')).toBeNull();
  });

  it('перегляд перенесення за вимкненого перемикача: список «було б» із поясненням', async () => {
    serve({ autoMark: true, transferEnabled: false }, {
      preview: { transferEnabled: false, years: [{ year: 2024, projects: [{ projectId: 3, code: 'LAND2024' }] }], blocked: [] },
    });
    await show();

    const dialog = await openDialog();
    await waitFor(() => expect(dialog.querySelector('[data-archive-transfer-preview-off]')).not.toBeNull());
    expect(dialog.querySelector('[data-archive-transfer-preview-year="2024"]')?.textContent).toBe('Year 2024: LAND2024');
  });

  it('✎ restore-tails: рік із чекаючим поверненням — окремим рядком із причиною, не серед «переїде»', async () => {
    serve(Defaults, {
      preview: {
        transferEnabled: true,
        years: [],
        blocked: [
          {
            year: 2023,
            projects: [{ projectId: 8, code: 'LAND2023' }],
            reasonKey: 'projects.archiveTransferPreview.restorePending',
          },
        ],
      },
    });
    await show();

    const dialog = await openDialog();
    await waitFor(() => expect(dialog.querySelector('[data-archive-transfer-preview-blocked="2023"]')).not.toBeNull());
    expect(dialog.querySelector('[data-archive-transfer-preview-blocked="2023"]')?.textContent).toBe(
      'Year 2023: LAND2023 — waiting to be returned from the archive, not moved tonight',
    );
    expect(dialog.querySelector('[data-archive-transfer-preview-year]')).toBeNull();
    expect(dialog.querySelector('[data-archive-transfer-preview-empty]')).not.toBeNull();
  });
});
