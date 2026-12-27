import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ProjectTemplatesSection } from '@/features/projects/ProjectTemplatesSection';
import { formatDate } from '@/shared/format';
import { loadCatalog } from '@/shared/i18n';
import { chooseOption } from '@/test/mantineSelect';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (етап 2, клієнт): вкладка Templates — колонка правила шаблону в проєкті (вид, політика помісячного
 * правила, кінець вікна шаблону) і редактор правила: помісячному потрібна політика, власне вікно — не ширше за проєктне
 * (межу видно), автоповернення — лише помісячному; збереження шле `PUT …/templates/{id}/rule`. Тексти — en-каталог сіду.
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

const base = { currentTemplateVersionId: 40, version: '1.0', layout: 'PerMonthCopies', documentCount: 0, yearEditWindow: false };
const Rows = [
  {
    ...base, projectTemplateId: 1, templateId: 4, templateCode: 'GEN', templateNameL10n: { values: { en: 'General' } }, isPrimary: true,
    ruleKind: 'Inherit', periodPolicyId: null, windowOffsetDays: null, yearEndAutoReopen: null, templateWindowEndsAtUtc: '2027-02-14T19:00:00Z',
  },
  {
    ...base, projectTemplateId: 2, templateId: 8, templateCode: 'LAND', templateNameL10n: { values: { en: 'Land' } }, isPrimary: false,
    ruleKind: 'WholeWindowYearData', periodPolicyId: null, windowOffsetDays: 10, yearEndAutoReopen: null, templateWindowEndsAtUtc: '2027-01-10T19:00:00Z',
  },
  {
    ...base, projectTemplateId: 3, templateId: 9, templateCode: 'WAT', templateNameL10n: { values: { en: 'Water' } }, isPrimary: false,
    ruleKind: 'Monthly', periodPolicyId: 8, windowOffsetDays: null, yearEndAutoReopen: false, templateWindowEndsAtUtc: '2027-02-14T19:00:00Z',
  },
];

const Policies = [
  { id: 7, code: 'STD', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 },
  { id: 8, code: 'FAST', openOffsetDays: 0, graceOffsetDays: 5, hardCloseOffsetDays: 10, yearGraceOffsetDays: 45 },
];

function serve(): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = String(init?.method ?? 'GET');

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (method !== 'GET') {
        sent.push({ method, path, body: JSON.parse(String(init?.body)) as unknown });
        return json(Rows[0]);
      }
      if (path.endsWith('/projects/period-policies')) return json(Policies);
      if (path.endsWith('/api/v1/projects/7/templates')) return json(Rows);
      return json(null);
    }),
  );
  return sent;
}

async function show(canEdit = true): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <ProjectTemplatesSection
          projectId={7}
          readOnly={!canEdit}
          rules={{ projectOffsetDays: 45, timeZoneId: 'Asia/Atyrau', monthlyProject: true, canEdit }}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await waitFor(() => expect(document.querySelector('[data-project-template="GEN"]')).not.toBeNull());
}

const ruleCell = (code: string): HTMLElement =>
  document.querySelector(`[data-project-template="${code}"] [data-project-template-rule]`) as HTMLElement;

async function edit(code: string): Promise<HTMLElement> {
  fireEvent.click(screen.getByRole('button', { name: `Change the rule of template ${code}` }));
  return screen.findByRole('dialog', { name: `Rule of template ${code}` });
}

const save = (dialog: HTMLElement): HTMLButtonElement => within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('вкладка Templates: правило шаблону в проєкті', () => {
  it('колонка показує вид правила, політику помісячного правила і кінець вікна шаблону', async () => {
    serve();
    await show();

    expect(screen.getByRole('columnheader', { name: 'Rule' })).toBeDefined();
    expect(ruleCell('GEN').getAttribute('data-project-template-rule')).toBe('Inherit');
    expect(ruleCell('GEN').textContent).toBe(`As in the projectWindow until ${day(2027, 2, 14)}`);
    expect(ruleCell('LAND').textContent).toBe(`Whole window: year dataWindow until ${day(2027, 1, 10)} (own: 10 days)`);
    // Код політики — з переліку політик (читається разом із таблицею).
    await waitFor(() => expect(ruleCell('WAT').textContent).toContain('Monthly: FAST'));
  });

  it('без права редагування колонка є, дії «Change rule» немає', async () => {
    serve();
    await show(false);

    expect(ruleCell('LAND').textContent).toContain('Whole window: year data');
    expect(document.querySelector('[data-project-template-rule-edit]')).toBeNull();
  });

  it('помісячному правилу потрібна політика; збереження шле правило з політикою', async () => {
    const sent = serve();
    await show();
    const dialog = await edit('GEN');

    expect(save(dialog).disabled).toBe(true);
    // Поля політики й автоповернення є лише в помісячного правила.
    expect(within(dialog).queryByRole('textbox', { name: 'Period policy' })).toBeNull();
    expect(within(dialog).queryByRole('textbox', { name: 'Closed periods after the year ends' })).toBeNull();

    await chooseOption(within(dialog).getByRole('textbox', { name: 'Rule' }), 'Monthly');
    expect(within(dialog).getByText('Periods close by the period policy chosen here, not by the policy of the project.')).toBeDefined();
    expect(save(dialog).disabled).toBe(true);

    await chooseOption(within(dialog).getByRole('textbox', { name: 'Period policy' }), 'FAST');
    await chooseOption(within(dialog).getByRole('textbox', { name: 'Closed periods after the year ends' }), 'Keep closed');
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toEqual({
      method: 'PUT',
      path: '/api/v1/projects/7/templates/1/rule',
      body: { ruleKind: 'Monthly', periodPolicyId: 8, windowOffsetDays: null, yearEndAutoReopen: false },
    });
  });

  it('власне вікно — від 0 до вікна проєкту: межу видно, число понад неї не зберігається', async () => {
    const sent = serve();
    await show();
    const dialog = await edit('LAND');

    expect(dialog.querySelector('[data-template-rule-window-end]')?.textContent).toBe(`Last day of the window now: ${day(2027, 1, 10)}.`);
    expect(within(dialog).getByRole('radio', { name: 'As in the project: 45 days' })).toBeDefined();
    const days = within(dialog).getByRole('textbox', { name: 'Days after the project year ends' });
    expect(days).toHaveProperty('value', '10');
    expect(within(dialog).getByText('From 0 to 45: not longer than the project window.')).toBeDefined();

    fireEvent.change(days, { target: { value: '46' } });
    await waitFor(() => expect(days.getAttribute('aria-invalid')).toBe('true'));
    expect(save(dialog).disabled).toBe(true);

    fireEvent.change(days, { target: { value: '30' } });
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.path).toBe('/api/v1/projects/7/templates/2/rule');
    // Не помісячне правило: політика й автоповернення йдуть `null`.
    expect(sent[0]?.body).toEqual({ ruleKind: 'WholeWindowYearData', periodPolicyId: null, windowOffsetDays: 30, yearEndAutoReopen: null });
  });

  it('«As in the project» знімає власне число шаблону', async () => {
    const sent = serve();
    await show();
    const dialog = await edit('LAND');

    fireEvent.click(within(dialog).getByRole('radio', { name: 'As in the project: 45 days' }));
    await waitFor(() => expect(save(dialog).disabled).toBe(false));
    fireEvent.click(save(dialog));

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.body).toEqual({ ruleKind: 'WholeWindowYearData', periodPolicyId: null, windowOffsetDays: null, yearEndAutoReopen: null });
  });
});
