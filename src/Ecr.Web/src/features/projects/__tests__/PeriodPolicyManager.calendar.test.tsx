import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { PeriodCalendarDto } from '@/api/types';
import { PeriodPolicyManager } from '@/features/projects/PeriodPolicyManager';
import { formatDate } from '@/shared/format';
import { loadCatalog } from '@/shared/i18n';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ policy-calendar (12.12, макет погоджено власником): «Manage policies» — календар із доріжкою на кожен шаблон проєкту,
 * поля зсувів живцем, попередження про наслідки збереження. Тексти — справжній en-каталог сіду; коди — нейтральні зразки.
 *
 * ⛔ Мутаційні докази (перевірено локально): без `onChange` чернетки в `PolicyEditor` — червоний «живцем»; без
 * `ruleKindOf` у `templateLanes` — червоний «доріжка на шаблон»; вікно за числом політики замість вікна проєкту —
 * червоний «вікно проєкту»; без гілки `period.state === 'Closed'` у `projectedPhase` — червоний модельний тест.
 */

const Catalog: Record<string, string> = {};
for (const row of readSeedEnCatalog().matchAll(/\(N'([^']+)',\s*N'[a-z]{2}',\s*N'((?:[^']|'')*)'/g)) {
  Catalog[row[1] ?? ''] = (row[2] ?? '').replace(/''/g, "'");
}

type State = PeriodCalendarDto['periods'][number]['state'];

const Std = { id: 7, code: 'STD', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 };
const Other = { id: 8, code: 'OTHER', openOffsetDays: 0, graceOffsetDays: 5, hardCloseOffsetDays: 10, yearGraceOffsetDays: 0 };

/** Стани 12.12.2026 за 0/15/45: січень–вересень закриті, жовтень пізні, листопад і грудень відкриті. */
const December: Record<number, State> = { 10: 'Grace', 11: 'Open', 12: 'Open' };

function calendarOf(policy: typeof Std, projectYearGrace: number): PeriodCalendarDto {
  return {
    projectId: 5,
    periodKind: 'Monthly',
    currentPeriodMode: 'Auto',
    timeZoneId: 'Asia/Atyrau',
    policy,
    projectYearGraceOffsetDays: projectYearGrace,
    effectiveWindowOffsetDays: projectYearGrace,
    periods: Array.from({ length: 12 }, (_, index) => {
      const month = index + 1;
      const mm = String(month).padStart(2, '0');
      const last = new Date(Date.UTC(2026, month, 0)).getUTCDate();
      return {
        id: month,
        periodKey: 202600 + month,
        year: 2026,
        sequence: month,
        state: December[month] ?? 'Closed',
        isCurrent: month === 12,
        periodEnd: `2026-${mm}-${String(last)}`,
        startsAt: `2026-${mm}-01T00:00:00+05:00`,
        graceEndsAt: null,
        endsAt: `2026-${mm}-01T00:00:00+05:00`,
        reopenedUntil: null,
      };
    }),
  } as unknown as PeriodCalendarDto;
}

const Templates = [
  { templateId: 1, templateCode: 'EMI', templateNameL10n: { values: { en: 'Emissions' } }, isPrimary: true, yearEditWindow: false },
  { templateId: 2, templateCode: 'WAT', templateNameL10n: { values: { en: 'Water balance' } }, isPrimary: false, yearEditWindow: true },
];

interface Sent {
  readonly method: string;
  readonly url: string;
  readonly body: unknown;
}

function serve(
  options: { readonly policies?: readonly unknown[]; readonly templates?: readonly unknown[]; readonly templatesFail?: boolean } = {},
): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = String(init?.method ?? 'GET');
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (method !== 'GET') {
        sent.push({ method, url, body: JSON.parse(String(init?.body)) as unknown });
        return json({ ...Std, id: 9, code: 'NEW_2027' });
      }
      if (url.includes('/period-policies')) return json(options.policies ?? [Std, Other]);
      if (url.includes('/templates')) {
        return options.templatesFail === true
          ? json({ title: 'Down', status: 503, errorCode: 'ECR-SYS-0503' }, 503)
          : json(options.templates ?? Templates);
      }
      return json(null);
    }),
  );
  return sent;
}

async function open(props: Parameters<typeof PeriodPolicyManager>[0]): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <PeriodPolicyManager {...props} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  fireEvent.click(screen.getByRole('button', { name: 'Manage policies' }));
  await screen.findByText('STD');
}

/** Дата так, як її читає `aria-label` смуги. */
function shown(y: number, m: number, d: number): string {
  return formatDate(new Date(Date.UTC(y, m - 1, d)), { dateStyle: 'medium', timeZone: 'UTC' });
}

function lane(name: RegExp): HTMLElement {
  const toggle = screen.getByRole('button', { name });
  const section = toggle.closest('section');
  if (section === null) throw new Error('доріжки немає');
  return section;
}

function barOf(scope: HTMLElement, periodKey: number): string {
  return scope.querySelector(`[data-policy-calendar-period="${String(periodKey)}"] [role="img"]`)?.getAttribute('aria-label') ?? '';
}

function input(name: string): HTMLElement {
  return screen.getByRole('textbox', { name });
}

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true });
  vi.setSystemTime(new Date('2026-12-12T06:00:00Z'));
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('PeriodPolicyManager — календар політики', () => {
  it('політика проєкту обрана одразу: заголовок, «Used by», легенда, доріжка на кожен шаблон з правилом', async () => {
    serve();
    await open({ calendar: calendarOf(Std, 45), projectCode: 'PRJ' });

    expect(await screen.findByText('PRJ · policy STD')).toBeDefined();
    expect(document.querySelector('[data-policy-used-by]')?.textContent).toBe('Used by PRJ');
    expect(screen.getByRole('list', { name: 'Legend' }).textContent).toContain('Late edits');

    await screen.findByRole('button', { name: 'Emissions (EMI)' });
    expect(lane(/Emissions/).querySelector('[data-policy-calendar-pill]')?.textContent).toBe('As in the project');
    expect(lane(/Water balance/).querySelector('[data-policy-calendar-pill]')?.textContent).toBe('Whole window: year data');
    expect(lane(/Emissions/).querySelector('[data-policy-calendar-summary]')?.textContent).toBe(
      `On time: Nov, Dec · Late edits: Oct · next: Oct locks ${formatDate(new Date(Date.UTC(2026, 11, 15)), { day: 'numeric', month: 'short', timeZone: 'UTC' })}`,
    );
  });

  it('розгорнути / «показати всі» / згорнути; доріжка року — один рядок і пояснення', async () => {
    serve();
    await open({ calendar: calendarOf(Std, 45), projectCode: 'PRJ' });
    const emissions = await screen.findByRole('button', { name: 'Emissions (EMI)' });

    expect(emissions.getAttribute('aria-expanded')).toBe('true');
    expect(lane(/Emissions/).querySelectorAll('[data-policy-calendar-period]')).toHaveLength(3);

    fireEvent.click(within(lane(/Emissions/)).getByRole('button', { name: 'Show all 12 periods' }));
    expect(lane(/Emissions/).querySelectorAll('[data-policy-calendar-period]')).toHaveLength(12);

    fireEvent.click(emissions);
    expect(emissions.getAttribute('aria-expanded')).toBe('false');
    expect([...lane(/Emissions/).querySelectorAll('[data-policy-calendar-period]')].map((row) => row.getAttribute('data-policy-calendar-period'))).toEqual(['202612']);

    const water = screen.getByRole('button', { name: 'Water balance (WAT)' });
    expect(water.getAttribute('aria-expanded')).toBe('false');
    expect(lane(/Water balance/).querySelectorAll('[data-policy-calendar-year]')).toHaveLength(1);
    fireEvent.click(water);
    expect(lane(/Water balance/).querySelector('[data-policy-calendar-year-note]')).not.toBeNull();
  });

  it('живцем: введення зсуву одразу рухає дату блокування на смузі', async () => {
    serve();
    await open({ calendar: calendarOf(Std, 45), projectCode: 'PRJ' });
    await screen.findByRole('button', { name: 'Emissions (EMI)' });

    expect(barOf(lane(/Emissions/), 202612)).toContain(`locks on ${shown(2027, 2, 14)}`);
    fireEvent.change(input('Locks after period end'), { target: { value: '60' } });
    // 31.12 + 60 = 01.03.2027.
    await waitFor(() => expect(barOf(lane(/Emissions/), 202612)).toContain(`locks on ${shown(2027, 3, 1)}`));
  });

  it('попередження про збереження: місяці, що міняють стан сьогодні; тіло PUT — чернетка, як і раніше', async () => {
    const sent = serve();
    await open({ calendar: calendarOf(Std, 45), projectCode: 'PRJ' });
    await screen.findByRole('button', { name: 'Emissions (EMI)' });

    // Незмінена чернетка — попередження немає.
    expect(document.querySelector('[data-policy-impact]')).toBeNull();

    fireEvent.change(input('Late after period end'), { target: { value: '10' } });
    fireEvent.change(input('Locks after period end'), { target: { value: '40' } });

    const impact = await waitFor(() => {
      const box = document.querySelector('[data-policy-impact]');
      if (box === null) throw new Error('попередження немає');
      return box;
    });
    expect(impact.querySelector('[data-policy-impact-period="202610"]')?.textContent).toBe('October 2026: Late edits → Locked');
    expect(impact.querySelector('[data-policy-impact-period="202611"]')?.textContent).toBe('November 2026: On time → Late edits');
    expect(impact.querySelectorAll('[data-policy-impact-period]')).toHaveLength(2);
    expect(impact.textContent).toContain('every project that uses this policy');
    expect(impact.querySelector('[data-policy-preview-locked-stay]')?.textContent).toBe(
      'Periods already locked stay locked; reopen them on the Periods tab.',
    );

    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toMatchObject({ method: 'PUT' });
    expect(sent[0]?.url).toContain('/api/v1/projects/period-policies/7');
    expect(sent[0]?.body).toEqual({ openOffsetDays: 0, graceOffsetDays: 10, hardCloseOffsetDays: 40, yearGraceOffsetDays: 45 });
  });

  it('вікно проєкту (політика 60, проєкт 45): доріжка «усе вікно» — за вікном проєкту; поля «Year grace» немає', async () => {
    serve({ policies: [{ ...Std, yearGraceOffsetDays: 60 }, Other] });
    await open({ calendar: calendarOf({ ...Std, yearGraceOffsetDays: 60 }, 45), projectCode: 'PRJ' });
    await screen.findByRole('button', { name: 'Water balance (WAT)' });

    const yearBar = (): string =>
      lane(/Water balance/).querySelector('[data-policy-calendar-year] [role="img"]')?.getAttribute('aria-label') ?? '';
    // 31.12.2026 + 45 днів вікна проєкту, а не 60 політики.
    expect(yearBar()).toContain(`late edits until ${shown(2027, 2, 14)} inclusive`);
    const water = screen.getByRole('button', { name: 'Water balance (WAT)' });
    if (water.getAttribute('aria-expanded') !== 'true') fireEvent.click(water);
    expect(lane(/Water balance/).querySelector('[data-policy-calendar-year-note]')?.textContent).toBe(
      'Year data can be edited until the template window ends, regardless of closed periods. Monthly data follows the period policy of the project.',
    );

    // Політика має три числа: «Year grace» з редактора прибрано, приміток про «свій річний запас» немає.
    expect(screen.queryByRole('textbox', { name: /Year grace/ })).toBeNull();
    expect(document.querySelector('[data-policy-calendar-own-year-grace]')).toBeNull();
    expect(document.querySelectorAll('.ecr-polcal-inputs input')).toHaveLength(3);
    // Без права на правила доріжка правило лише показує.
    expect(document.querySelector('[data-policy-calendar-rule-edit]')).toBeNull();
  });

  it('доріжка шаблону за його правилом: власне вікно 10 днів; «Change rule» відкриває редактор правила', async () => {
    serve({
      templates: [
        { ...Templates[0], projectTemplateId: 11, ruleKind: 'Inherit', periodPolicyId: null, windowOffsetDays: null, yearEndAutoReopen: null },
        { ...Templates[1], projectTemplateId: 12, ruleKind: 'WholeWindowAll', periodPolicyId: null, windowOffsetDays: 10, yearEndAutoReopen: null },
      ],
    });
    await open({ calendar: calendarOf(Std, 45), projectCode: 'PRJ', canEditRules: true });
    await screen.findByRole('button', { name: 'Water balance (WAT)' });

    expect(lane(/Water balance/).querySelector('[data-policy-calendar-pill]')?.textContent).toBe('Whole window: all data');
    // Власне вікно шаблону: 31.12.2026 + 10 днів, а не 45 проєкту.
    expect(
      lane(/Water balance/).querySelector('[data-policy-calendar-year] [role="img"]')?.getAttribute('aria-label') ?? '',
    ).toContain(`late edits until ${shown(2027, 1, 10)} inclusive`);

    // Вісь тягнеться до кінця вікна проєкту: 12 місяців року і січень–лютий наступного.
    expect(Number(document.querySelector('[data-policy-calendar-months]')?.getAttribute('data-policy-calendar-months'))).toBe(14);

    fireEvent.click(screen.getByRole('button', { name: 'Change the rule of template WAT' }));
    const editor = await screen.findByRole('dialog', { name: 'Rule of template WAT' });
    expect(within(editor).getByRole('textbox', { name: 'Rule' })).toHaveProperty('value', 'Whole window: all data');
    expect(within(editor).getByText('From 0 to 45: not longer than the project window.')).toBeDefined();
  });

  it('чужа політика — на зразковому році з узагальненими доріжками', async () => {
    serve();
    await open({ calendar: calendarOf(Std, 45), projectCode: 'PRJ' });

    fireEvent.click(screen.getByRole('button', { name: 'Edit policy OTHER' }));
    expect(await screen.findByText('Policy OTHER · sample year 2026')).toBeDefined();
    expect(document.querySelector('[data-policy-calendar]')?.getAttribute('data-policy-calendar')).toBe('sample');
    expect(document.querySelector('[data-policy-sample-note]')?.textContent).toBe('Not used by PRJ, so it is shown on a sample year.');
    expect([...document.querySelectorAll('[data-policy-calendar-lane]')].map((section) => section.getAttribute('data-policy-calendar-lane'))).toEqual([
      'periodic',
      'year',
    ]);
  });

  it('перелік шаблонів не прочитався — одна узагальнена доріжка, редактор працює', async () => {
    serve({ templatesFail: true });
    await open({ calendar: calendarOf(Std, 45), projectCode: 'PRJ' });

    expect(await screen.findByRole('button', { name: 'Monthly-rule templates' })).toBeDefined();
    expect(document.querySelectorAll('[data-policy-calendar-lane]')).toHaveLength(1);
    expect(screen.getByRole('button', { name: 'Save' })).toBeDefined();
  });

  it('нова політика: той самий редактор на зразковому році, POST з кодом і чотирма зсувами', async () => {
    const sent = serve();
    await open({ calendar: calendarOf(Std, 45), projectCode: 'PRJ' });

    fireEvent.click(screen.getByRole('button', { name: 'New policy' }));
    expect(await screen.findByText('New policy · sample year 2026')).toBeDefined();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();

    fireEvent.change(screen.getByRole('textbox', { name: 'Code' }), { target: { value: 'NEW_2027' } });
    fireEvent.change(input('Opens, days from period start'), { target: { value: '-3' } });
    fireEvent.click(screen.getByRole('button', { name: 'Add policy' }));

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toMatchObject({ method: 'POST' });
    expect(sent[0]?.body).toEqual({
      code: 'NEW_2027',
      openOffsetDays: -3,
      graceOffsetDays: 15,
      hardCloseOffsetDays: 45,
      yearGraceOffsetDays: 45,
    });
  });
});
