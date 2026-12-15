import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { NextYearPanel } from '@/features/projects/NextYearPanel';
import type { ProjectRolloverView } from '@/features/projects/rolloverApi';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (етап 5, §8.5): блок «Next-year project» вкладки Lifecycle — сусідні роки посиланнями, позначка
 * «створено автоматично», чернетка наступника з переходом до активації, попередження перед активацією, дія «створити»
 * з підтвердженням і лічильниками перенесеного/пропущеного з відповіді сервера. Тексти — справжній en-каталог.
 *
 * ⛔ Мутації (локально): у `NextYearPanel` показувати кнопку без `view.canCreate` — червоний «без canCreate кнопки
 * немає»; не показувати `streamBindingsSkipped` — червоний «відповідь з пропусками»; прибрати `enabled: canManage` —
 * червоний «без права блоку немає і запиту немає».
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

const Base: ProjectRolloverView = {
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

const Copied = {
  templates: 3,
  routes: 2,
  grants: 5,
  roleScopes: 1,
  streamBindings: 4,
  streamBindingsSkipped: 2,
  sourceProjects: 1,
  sourceProjectsSkipped: 1,
};

function serve(
  view: ProjectRolloverView | 'fail',
  options: { readonly refuse?: boolean; readonly copied?: typeof Copied } = {},
): { sent: Sent[]; reads: string[] } {
  const sent: Sent[] = [];
  const reads: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = String(init?.method ?? 'GET');
      const body = init?.body === undefined || init.body === null ? null : (JSON.parse(String(init.body)) as unknown);

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (method !== 'GET') sent.push({ method, path, body });
      else reads.push(path);

      if (path.endsWith('/projects/7/rollover')) {
        if (method === 'POST') {
          return options.refuse === true
            ? json(
                {
                  status: 409, errorCode: 'ECR-PRD-0409', messageKey: 'err.ECR-PRD-0409.rolloverCodeTaken', title: 'refused',
                  code: 'NEXT_PRJ',
                },
                409,
              )
            : json({
                ...Base,
                status: 'Created',
                canCreate: false,
                createdAt: '2026-12-14T08:00:00Z',
                successor: { projectId: 8, code: 'NEXT_PRJ', status: 'Draft' },
                copied: options.copied ?? Copied,
              });
        }
        return view === 'fail' ? json({ status: 500, errorCode: 'ECR-SYS-0500', title: 'boom' }, 500) : json(view);
      }
      if (path.endsWith('/api/v1/me')) return json({ permissions: [], grants: {}, denies: [], userId: 1, userName: 'me' });
      if (path.endsWith('/api/v1/projects')) return json({ items: [], nextCursor: null, totalCount: 0 });
      return json(null);
    }),
  );
  return { sent, reads };
}

async function show(props: { canManage?: boolean; projectStatus?: string } = {}): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <NextYearPanel projectId={7} projectStatus={props.projectStatus ?? 'Active'} canManage={props.canManage ?? true} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const panel = (): HTMLElement => document.querySelector('[data-project-next-year]') as HTMLElement;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('блок «Next-year project»', () => {
  it('показ: сусідні роки посиланнями, «створено автоматично», чернетка наступника з переходом до активації', async () => {
    serve({
      ...Base,
      canCreate: false,
      status: 'Created',
      createdAutomatically: true,
      createdAt: '2026-11-01T05:00:00Z',
      predecessor: { projectId: 5, code: 'PRJ_2025', status: 'Archived' },
      successor: { projectId: 8, code: 'PRJ_2027', status: 'Draft' },
    });
    await show();

    const previous = await screen.findByRole('link', { name: 'PRJ_2025' });
    expect(previous.getAttribute('href')).toBe('/projects/5/lifecycle');
    expect(screen.getByRole('link', { name: 'PRJ_2027' }).getAttribute('href')).toBe('/projects/8/lifecycle');
    expect(panel().querySelector('[data-rollover-auto]')?.textContent).toBe('Created automatically');
    expect(panel().textContent).toContain('PRJ_2027 is a draft: it does not take data until it is activated.');
    expect(screen.getByRole('link', { name: 'Go to activation of PRJ_2027' }).getAttribute('href')).toBe('/projects/8/lifecycle');
    // Наступник уже є — дії «створити» немає.
    expect(screen.queryByRole('button', { name: 'Create next-year project' })).toBeNull();
  });

  it('права: без Project.Manage з грантом Manage блоку немає і стан не читається', async () => {
    const { reads } = serve(Base);
    await show({ canManage: false });

    // Дати запитам шанс піти (вимкнений запит не піде й після паузи).
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(panel()).toBeNull();
    expect(reads.filter((path) => path.endsWith('/rollover'))).toEqual([]);
  });

  it('права: сервер не дає створити (canCreate = false) — кнопки немає; проєкт не на один рік — причина видима', async () => {
    serve({ ...Base, canCreate: false, eligible: false, suggestedCode: null, targetYear: null });
    await show();

    await waitFor(() => expect(panel().querySelector('[data-rollover-not-eligible]')).not.toBeNull());
    expect(panel().querySelector('[data-rollover-not-eligible]')?.textContent).toBe(
      'The project does not cover a single calendar year, so a next-year project is not created for it.',
    );
    expect(screen.queryByRole('button', { name: 'Create next-year project' })).toBeNull();
  });

  it('видалена чернетка: стан пояснено, кнопка створення є', async () => {
    serve({ ...Base, status: 'DeletedByUser' });
    await show();

    await screen.findByRole('button', { name: 'Create next-year project' });
    expect(panel().textContent).toContain('The draft was deleted. The system will not create it again');
    expect(panel().querySelector('[data-rollover-auto-state]')?.textContent).toBe(
      'The system creates the draft by itself 60 days before the year ends.',
    );
  });

  it('дія: підтвердження з кодом, POST з кодом, результат — лічильники перенесеного й пропущеного', async () => {
    const { sent } = serve(Base);
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Create next-year project' }));
    const dialog = await screen.findByRole('dialog', { name: 'Create the project for 2027' });
    const code = within(dialog).getByRole('textbox', { name: /Code of the new project/ }) as HTMLInputElement;
    expect(code.value).toBe('PRJ_2027');
    expect(sent).toEqual([]);

    fireEvent.change(code, { target: { value: '  NEXT_PRJ ' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Create draft' }));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]).toEqual({ method: 'POST', path: '/api/v1/projects/7/rollover', body: { code: 'NEXT_PRJ' } });

    const result = await waitFor(() => {
      const node = panel().querySelector('[data-rollover-result]');
      expect(node).not.toBeNull();
      return node as HTMLElement;
    });
    const text = result.textContent ?? '';
    expect(text).toContain('What was copied to NEXT_PRJ');
    expect(text).toContain('Templates: 3');
    expect(text).toContain('Approval routes: 2');
    expect(text).toContain('Project access entries (granted and denied): 5');
    expect(text).toContain('Stream bindings: 4');
    expect(text).toContain('Not copied');
    expect(text).toContain('Stream bindings (one stream — one object rule): 2. Add them manually.');
    expect(text).toContain('Document source project records already present for the new year (left unchanged): 1');
    // Стан оновлено відповіддю: наступник — посилання, кнопки створення більше немає.
    expect(screen.getByRole('link', { name: 'NEXT_PRJ' }).getAttribute('href')).toBe('/projects/8/lifecycle');
    expect(screen.queryByRole('button', { name: 'Create next-year project' })).toBeNull();
  });

  it('дія без пропусків — «Everything was copied.»', async () => {
    serve(Base, { copied: { ...Copied, streamBindingsSkipped: 0, sourceProjectsSkipped: 0 } });
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Create next-year project' }));
    const dialog = await screen.findByRole('dialog', { name: 'Create the project for 2027' });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Create draft' }));

    await waitFor(() => expect(panel().querySelector('[data-rollover-skipped="none"]')?.textContent).toBe('Everything was copied.'));
  });

  it('помилка дії: відмова сервера лишається в діалозі; порожній код — кнопка вимкнена з причиною', async () => {
    const { sent } = serve(Base, { refuse: true });
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Create next-year project' }));
    const dialog = await screen.findByRole('dialog', { name: 'Create the project for 2027' });
    const code = within(dialog).getByRole('textbox', { name: /Code of the new project/ });
    const confirm = within(dialog).getByRole('button', { name: 'Create draft' }) as HTMLButtonElement;

    fireEvent.change(code, { target: { value: '   ' } });
    await waitFor(() => expect(confirm.disabled).toBe(true));
    expect(dialog.querySelector('[data-disabled-reason]')).not.toBeNull();
    fireEvent.click(confirm);
    expect(sent).toEqual([]);

    fireEvent.change(code, { target: { value: 'NEXT_PRJ' } });
    await waitFor(() => expect(confirm.disabled).toBe(false));
    fireEvent.click(confirm);

    const alert = await within(dialog).findByRole('alert');
    expect(alert.textContent).toContain('ECR-PRD-0409');
    expect(panel().querySelector('[data-rollover-result]')).toBeNull();
  });

  it('помилка читання стану — стан помилки з повтором, а не порожній блок', async () => {
    serve('fail');
    await show();

    await waitFor(() => expect(within(panel()).getByRole('alert')).toBeDefined());
    expect(within(panel()).getByRole('button', { name: /retry|try again/i })).toBeDefined();
    expect(screen.queryByRole('button', { name: 'Create next-year project' })).toBeNull();
  });

  it('цей проєкт — чернетка наступного року: підказка про активацію і попередження перед нею', async () => {
    serve({
      ...Base,
      canCreate: false,
      eligible: true,
      predecessor: { projectId: 5, code: 'PRJ_2026', status: 'Active' },
      activationWarnings: ['noTemplates', 'yearSourcesMissing'],
    });
    await show({ projectStatus: 'Draft' });

    await waitFor(() => expect(panel().querySelector('[data-rollover-warnings]')).not.toBeNull());
    const warnings = panel().querySelector('[data-rollover-warnings]')?.textContent ?? '';
    expect(warnings).toContain('Before activation, check');
    expect(warnings).toContain('No templates are attached to the project.');
    expect(warnings).toContain('The document source project is not set for this year.');
    expect(warnings).toContain('These are warnings: activation is still allowed.');
    expect(panel().querySelector('[data-rollover-this-draft]')?.textContent).toContain('"Activate project…"');
  });
});
