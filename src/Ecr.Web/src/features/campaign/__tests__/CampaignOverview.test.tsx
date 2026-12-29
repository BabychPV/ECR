import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { JSX } from 'react';
import type { CurrentUserDto } from '@/api/types';
import { ForbiddenPage } from '@/app/ForbiddenPage';
import { RouteGuard } from '@/app/RouteGuard';
import { routes } from '@/app/routes';
import type {
  CampaignDocumentRow,
  CampaignDocuments,
  CampaignDocumentTotals,
  CampaignProjectRow,
} from '@/features/campaign/api';
import { CampaignOverview } from '@/features/campaign/CampaignOverview';
import { CampaignOverviewPage } from '@/pages/admin/CampaignOverviewPage';
import { MeQueryKey } from '@/shared/session/useSession';
import { testTheme } from '@/test/render';

/**
 * Overview of the by-document reporting campaign — mockup ★ (`/admin/campaign`, `GET /api/v1/campaign/documents`).
 *
 * ⛔ Assertions this file exists for:
 *   1. the verdict — server numbers (`totals`): "Behind" = overdue + at risk, red only > 0 (`L3`);
 *   2. chips and flow band stages — a SERVER filter (a request with `filter=`), not a client-side page filter;
 *   3. grouping lays the server-ordered rows into sections (project / report type / who must act);
 *   4. R-1: `null` → "—" (never 0), no chips and no band, the explanation is present;
 *   5. L10: a refusal — an error, not "nothing needs attention"; an empty period — an explanation;
 *   6. B4: a document without the right to open — a disabled "No access" with a reason, not a link to a 403;
 *   7. "Load more" takes the next cursor; without the right `Report.ViewCampaign` the request does not go.
 */

const Period = 202601;

const Refusal = {
  type: 'about:blank',
  title: 'Internal Server Error',
  status: 500,
  detail: 'кампанію прочитати не вдалося',
  errorCode: 'ECR-SYS-0500',
  correlationId: 'cid-campaign-1',
  messageKey: 'err.ECR-SYS-0500.unexpected',
};

function project(id: number, code: string, extra: Partial<CampaignProjectRow> = {}): CampaignProjectRow {
  return {
    projectId: id,
    projectCode: code,
    nameL10n: { values: { en: `Project ${code}` } },
    documents: 3,
    approved: 1,
    overdue: 1,
    atRisk: 0,
    attention: 2,
    lastDay: '2026-02-15',
    daysLeft: 2,
    windowLastDay: '2027-02-14',
    ownerName: 'Owner',
    ...extra,
  };
}

function row(id: number, extra: Partial<CampaignDocumentRow> = {}): CampaignDocumentRow {
  return {
    documentId: id,
    documentCode: `DOC-${String(id)}`,
    nameL10n: { values: { en: `Document ${String(id)}` } },
    templateId: 50,
    templateNameL10n: { values: { en: 'Emissions' } },
    projectId: 10,
    projectCode: 'P10',
    state: 'Draft',
    draft: 1,
    submitted: 0,
    rejected: 0,
    approved: 0,
    waived: 0,
    returned: 0,
    progress: 'Overdue',
    attention: 'Overdue',
    lastDay: '2026-02-15',
    daysLeft: -1,
    ownLastDay: false,
    waitingSince: null,
    waitingDays: null,
    nextStep: { actor: 'DataEntry', names: ['Alice'], namesTruncated: false },
    canOpen: true,
    ...extra,
  };
}

function totals(extra: Partial<CampaignDocumentTotals> = {}): CampaignDocumentTotals {
  return {
    projects: 2,
    documents: 10,
    draft: 3,
    submitted: 2,
    rejected: 1,
    approved: 4,
    sheetsTotal: 30,
    sheetsDraft: 6,
    sheetsSubmitted: 5,
    sheetsRejected: 2,
    sheetsApproved: 15,
    sheetsWaived: 2,
    overdue: 2,
    atRisk: 1,
    inProgress: 3,
    done: 4,
    attention: 4,
    rework: 1,
    onTrack: 2,
    ...extra,
  };
}

/**
 * Server response. Rows are already in server order: 1 (P10, overdue), 2 (P11, at risk, without the right to
 * open), 3 (P10, rejected). Grouping by project shows them in sections: P10 → 1, 3; P11 → 2.
 */
function response(extra: Partial<CampaignDocuments> = {}): CampaignDocuments {
  return {
    periodKey: Period,
    atRiskDays: 3,
    totals: totals(),
    nextDeadline: { lastDay: '2026-02-15', daysLeft: 2, projectCodes: ['P10'], documents: 3 },
    projects: [project(10, 'P10'), project(11, 'P11', { overdue: 0, atRisk: 0 })],
    items: [
      row(1),
      row(2, { projectId: 11, projectCode: 'P11', attention: 'AtRisk', canOpen: false }),
      row(3, {
        attention: 'Rework',
        state: 'Rejected',
        rejected: 1,
        draft: 0,
        nextStep: { actor: 'Approver', names: ['Bob'], namesTruncated: true },
      }),
    ],
    matching: 3,
    nextCursor: null,
    filterApplied: true,
    ...extra,
  };
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

/** Server stub; remembers the campaign request URLs. */
function mockServer(
  answer: CampaignDocuments | 'refuse' | ((url: URL) => CampaignDocuments),
  profile: CurrentUserDto | null = null,
): { urls: () => URL[] } {
  const urls: URL[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/campaign/documents')) {
        const parsed = new URL(url, 'http://localhost');
        urls.push(parsed);
        if (answer === 'refuse') return json(Refusal, 500);

        return json(typeof answer === 'function' ? answer(parsed) : answer);
      }

      if (url.includes('/me')) return json(profile);
      if (url.includes('/api/v1/projects')) return json({ items: [{ id: 11, code: 'P11', periodKind: 'Quarterly' }], nextCursor: null, totalCount: 1 });

      return json(null);
    }),
  );

  return { urls: () => urls };
}

function newClient(): QueryClient {
  return new QueryClient({ defaultOptions: { queries: { retry: false } } });
}

function show(ui: JSX.Element, client = newClient()): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[`/admin/campaign?periodKey=${String(Period)}`]}>
          <Routes>
            <Route path="/admin/campaign" element={ui} />
            <Route path="/403" element={<ForbiddenPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** A verdict fact; waits until the verdict appears. */
async function fact(id: string): Promise<Element> {
  return waitFor(() => {
    const node = document.querySelector(`[data-fact="${id}"]`);
    expect(node).not.toBeNull();
    return node as Element;
  });
}

/** Document numbers in display order. */
function shownDocuments(): string[] {
  return [...document.querySelectorAll('tbody tr[data-row-key]')].map((tr) => tr.getAttribute('data-row-key') ?? '');
}

/** Section keys in display order. */
function sectionKeys(): string[] {
  return [...document.querySelectorAll('section[data-group]')].map((s) => s.getAttribute('data-group') ?? '');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('кампанія ★: вердикт', () => {
  it('Behind = прострочені + під ризиком із totals сервера, червоне, бо > 0', async () => {
    mockServer(response());
    show(<CampaignOverview periodKey={Period} />);

    const behind = await fact('behind');

    expect(behind.querySelector('[data-fact-value]')?.textContent).toContain('count=3');
    expect(behind.querySelector('[data-fact-value]')?.textContent).toContain('documents=10');
    expect(behind.getAttribute('data-fact-bad')).toBe('true');
    expect((await fact('approved')).textContent).toContain('count=4');
    // Submitted required: 5 submitted + 15 approved of 30 − 2 "not submitted".
    expect((await fact('approved')).textContent).toContain('submitted=20');
    expect((await fact('approved')).textContent).toContain('required=28');
    expect((await fact('next')).textContent).toContain('P10');
  });

  it('дзеркало L3: нікого позаду — без червоного, пояснення «ніхто не позаду»', async () => {
    mockServer(response({ totals: totals({ overdue: 0, atRisk: 0, attention: 1 }) }));
    show(<CampaignOverview periodKey={Period} />);

    const behind = await fact('behind');

    expect(behind.getAttribute('data-fact-bad')).toBeNull();
    expect(behind.textContent).toContain('campaign.att.behindNone');
  });

  it('один проєкт — «Last day to submit» з його днем і незатвердженими документами', async () => {
    mockServer(response({ projects: [project(10, 'P10', { daysLeft: -1 })] }));
    show(<CampaignOverview periodKey={Period} />);

    const next = await fact('next');

    expect(next.textContent).toContain('campaign.lastSubmissionDay');
    expect(next.textContent).toContain('count=2');
    expect(next.getAttribute('data-fact-bad')).toBe('true');
  });
});

describe('кампанія ★: фільтри на сервері', () => {
  it('типово — чип «Needs attention» (filter=Attention); клік чипа — новий запит із його фільтром', async () => {
    const server = mockServer(response());
    show(<CampaignOverview periodKey={Period} />);

    await waitFor(() => expect(shownDocuments()).toEqual(['1', '3', '2']));
    expect(server.urls()[0]?.searchParams.get('filter')).toBe('Attention');
    expect(server.urls()[0]?.searchParams.get('periodKey')).toBe(String(Period));

    fireEvent.click(document.querySelector('[data-chip="Overdue"]') as Element);

    await waitFor(() => expect(server.urls().at(-1)?.searchParams.get('filter')).toBe('Overdue'));
    await waitFor(() =>
      expect(document.querySelector('[data-chip="Overdue"]')?.getAttribute('aria-pressed')).toBe('true'),
    );
  });

  it('тон чипа — лише в проблеми і лише коли > 0', async () => {
    mockServer(response({ totals: totals({ atRisk: 0 }) }));
    show(<CampaignOverview periodKey={Period} />);

    await screen.findByTestId('campaign-chips');

    expect(document.querySelector('[data-chip="Overdue"]')?.getAttribute('data-chip-tone')).toBe('danger');
    expect(document.querySelector('[data-chip="AtRisk"]')?.getAttribute('data-chip-tone')).toBeNull();
    expect(document.querySelector('[data-chip="OnTrack"]')?.getAttribute('data-chip-tone')).toBeNull();
  });

  it('етап смуги потоку — серверний фільтр документів із аркушами цього стану; повторний клік — назад', async () => {
    const server = mockServer(response());
    show(<CampaignOverview periodKey={Period} />);

    const flow = await screen.findByTestId('campaign-flow');
    const rejected = (): Element => document.querySelector('[data-stage="Rejected"]') as Element;

    expect(rejected().className).toContain('bad');
    expect(rejected().querySelector('[data-stage-count]')?.textContent).toContain('2');
    // Approved is not a button: it is the "Approved" chip.
    expect(flow.querySelector('[data-stage="Approved"]')?.tagName).toBe('DIV');

    fireEvent.click(rejected());
    await waitFor(() => expect(server.urls().at(-1)?.searchParams.get('filter')).toBe('HasRejected'));
    await waitFor(() => expect(rejected().getAttribute('aria-pressed')).toBe('true'));

    fireEvent.click(rejected());
    await waitFor(() => expect(server.urls().at(-1)?.searchParams.get('filter')).toBe('Attention'));
  });

  it('дзеркало L3: відхилених немає — етап не червоний', async () => {
    mockServer(response({ totals: totals({ sheetsRejected: 0 }) }));
    show(<CampaignOverview periodKey={Period} />);

    const flow = await screen.findByTestId('campaign-flow');

    expect(flow.querySelector('[data-stage="Rejected"]')?.className).not.toContain('bad');
  });

  it('пошук іде на сервер параметром search', async () => {
    const server = mockServer(response());
    show(<CampaignOverview periodKey={Period} />);

    const search = await screen.findByTestId('campaign-search');
    fireEvent.change(search, { target: { value: 'DOC-2' } });

    await waitFor(() => expect(server.urls().at(-1)?.searchParams.get('search')).toBe('DOC-2'), { timeout: 3000 });
  });

  it('F-6: вибраний проєкт — запит із projectId, вердикт і чипи з підсумків для нього, рядок обсягу називає проєкт', async () => {
    const forP11 = response({
      totals: totals({ projects: 1, documents: 3, overdue: 0, atRisk: 1, attention: 1, rework: 0, onTrack: 1, done: 1 }),
      nextDeadline: { lastDay: '2026-02-20', daysLeft: 7, projectCodes: ['P11'], documents: 1 },
      items: [row(2, { projectId: 11, projectCode: 'P11', attention: 'AtRisk' })],
      matching: 1,
    });
    const server = mockServer((url) => (url.searchParams.get('projectId') === '11' ? forP11 : response()));
    show(<CampaignOverview periodKey={Period} />);

    await waitFor(() => expect(shownDocuments()).toEqual(['1', '3', '2']));
    const scope = (): Element | null => document.querySelector('[data-campaign-scope]');
    expect(scope()?.getAttribute('data-campaign-scope')).toBe('period');
    expect(scope()?.textContent).toContain('campaign.countersScope');

    fireEvent.click(screen.getByRole('textbox', { name: '⟦campaign.att.project⟧' }));
    fireEvent.click(await screen.findByRole('option', { name: 'P11 — Project P11' }));

    await waitFor(() => expect(server.urls().at(-1)?.searchParams.get('projectId')).toBe('11'));
    await waitFor(() => expect(shownDocuments()).toEqual(['2']));
    expect(document.querySelector('[data-chip="Overdue"] [data-chip-count]')?.textContent).toBe('0');
    expect(document.querySelector('[data-chip="AtRisk"] [data-chip-count]')?.textContent).toBe('1');
    expect(document.querySelector('[data-chip="All"] [data-chip-count]')?.textContent).toBe('3');
    expect((await fact('behind')).querySelector('[data-fact-value]')?.textContent).toContain('documents=3');
    expect((await fact('next')).textContent).toContain('P11');
    expect(scope()?.getAttribute('data-campaign-scope')).toBe('filtered');
    expect(scope()?.textContent).toContain('campaign.att.scopeProject');
    expect(scope()?.textContent).toContain('project=P11');
    // The project has quarters: 202601 is the first of them, not January.
    await waitFor(() => expect(scope()?.textContent).toContain('periods.quarterOf (quarter=1, year=2026)'));
    // The project choice stays: the server returns the list of projects in full.
    expect(screen.getByRole('textbox', { name: '⟦campaign.att.project⟧' })).toBeTruthy();
  });

  it('F-6: пошук без збігів — нульові підсумки обсягу, але шапка з пошуком лишається, а не «у періоді нічого»', async () => {
    const nothing = response({
      totals: totals({ projects: 0, documents: 0, overdue: 0, atRisk: 0, attention: 0, rework: 0, onTrack: 0, done: 0 }),
      nextDeadline: null,
      items: [],
      matching: 0,
    });
    const server = mockServer((url) => (url.searchParams.get('search') === 'zzz' ? nothing : response()));
    show(<CampaignOverview periodKey={Period} />);

    fireEvent.change(await screen.findByTestId('campaign-search'), { target: { value: 'zzz' } });
    await waitFor(() => expect(server.urls().at(-1)?.searchParams.get('search')).toBe('zzz'), { timeout: 3000 });

    const empty = await screen.findByTestId('campaign-list-empty');
    expect(empty.textContent).toContain('campaign.att.noMatch');
    expect(screen.queryByText('⟦campaign.emptyTitle⟧')).toBeNull();
    expect(screen.getByTestId('campaign-search')).toBeTruthy();
    expect(document.querySelector('[data-chip="All"] [data-chip-count]')?.textContent).toBe('0');
    const scope = document.querySelector('[data-campaign-scope]');
    expect(scope?.textContent).toContain('campaign.att.scopeSearch');
    expect(scope?.textContent).toContain('search=zzz');
  });

  it('«Not shown» на типовому чипі: on track і approved із totals, «Show all» — filter=All', async () => {
    const server = mockServer(response());
    show(<CampaignOverview periodKey={Period} />);

    const folded = await screen.findByTestId('campaign-folded');

    expect(folded.textContent).toContain('onTrack=2');
    expect(folded.textContent).toContain('done=4');

    fireEvent.click(within(folded).getByText(/campaign\.att\.showAll/));
    await waitFor(() => expect(server.urls().at(-1)?.searchParams.get('filter')).toBe('All'));
  });
});

describe('кампанія ★: групування', () => {
  it('за проєктом — секції в порядку першої появи, заголовок із «Behind» проєкту', async () => {
    mockServer(response());
    show(<CampaignOverview periodKey={Period} />);

    await waitFor(() => expect(sectionKeys()).toEqual(['p:10', 'p:11']));
    const first = document.querySelector('section[data-group="p:10"]') as Element;

    expect(first.className).toContain('bad');
    expect(first.querySelector('[data-section-shown]')?.textContent).toBe('2');
    expect(first.querySelector('[data-section-behind]')?.textContent).toContain('count=1');
    expect(document.querySelector('section[data-group="p:11"]')?.className).toContain('warn');
  });

  it('«Who must act» — секції за роллю й людьми, з іменами (B2)', async () => {
    mockServer(response());
    show(<CampaignOverview periodKey={Period} />);

    await waitFor(() => expect(shownDocuments()).toEqual(['1', '3', '2']));
    fireEvent.click(screen.getByText('⟦campaign.att.group.actor⟧'));

    await waitFor(() => expect(sectionKeys()).toEqual(['a:DataEntry|Alice', 'a:Approver|Bob']));
    expect(document.querySelector('section[data-group="a:Approver|Bob"] [data-group-names]')?.textContent).toBe('Bob');
    // A truncated list of names is labelled as truncated.
    expect(document.querySelector('[data-next-step="Approver"]')?.textContent).toContain('campaign.att.namesMore');
  });

  it('за типом звіту — одна секція для одного шаблону', async () => {
    mockServer(response());
    show(<CampaignOverview periodKey={Period} />);

    await waitFor(() => expect(shownDocuments()).toEqual(['1', '3', '2']));
    fireEvent.click(screen.getByText('⟦campaign.att.group.template⟧'));

    await waitFor(() => expect(sectionKeys()).toEqual(['t:50']));
    expect(shownDocuments()).toEqual(['1', '2', '3']);
  });
});

describe('кампанія ★: R-1', () => {
  it('станозалежне приховане — «—» замість нулів, без чипів і смуги, з поясненням; перелік є', async () => {
    const hidden = totals({
      draft: null,
      submitted: null,
      rejected: null,
      approved: null,
      sheetsTotal: null,
      sheetsDraft: null,
      sheetsSubmitted: null,
      sheetsRejected: null,
      sheetsApproved: null,
      sheetsWaived: null,
      overdue: null,
      atRisk: null,
      inProgress: null,
      done: null,
      attention: null,
      rework: null,
      onTrack: null,
    });
    const hiddenRow = row(1, {
      state: null,
      draft: null,
      submitted: null,
      rejected: null,
      approved: null,
      waived: null,
      returned: null,
      progress: null,
      attention: null,
      nextStep: null,
    });
    mockServer(response({ totals: hidden, items: [hiddenRow], filterApplied: false, matching: 1 }));
    show(<CampaignOverview periodKey={Period} />);

    expect((await fact('behind')).querySelector('[data-fact-value]')?.textContent).toBe('—');
    expect((await fact('approved')).querySelector('[data-fact-value]')?.textContent).toBe('—');
    expect(await screen.findByTestId('campaign-hidden')).toBeTruthy();
    expect(screen.queryByTestId('campaign-chips')).toBeNull();
    expect(screen.queryByTestId('campaign-flow')).toBeNull();
    expect(screen.queryByTestId('campaign-folded')).toBeNull();

    const tr = document.querySelector('tbody tr[data-row-key="1"]') as Element;
    const cells = [...tr.querySelectorAll('td')].map((td) => td.textContent);

    // Status, "why", next step — "—", and not a single zero.
    expect(cells.slice(1, 4)).toEqual(['—', '—', '—']);
    expect(tr.textContent).not.toMatch(/\b0\b/);
  });
});

describe('кампанія ★: L10 і порожнеча', () => {
  it('відмова сервера — помилка, а не «нічого не потребує уваги»', async () => {
    mockServer('refuse');
    show(<CampaignOverview periodKey={Period} />);

    const alert = await screen.findByRole('alert');

    expect(alert.textContent).toContain('ECR-SYS-0500');
    expect(screen.queryByText('⟦campaign.att.nothingNeedsAttention⟧')).toBeNull();
    expect(document.querySelector('[data-fact]')).toBeNull();
  });

  it('період без документів — пояснення, а не вердикт із нулями', async () => {
    mockServer(response({ totals: totals({ documents: 0, projects: 0 }), items: [], projects: [], matching: 0 }));
    show(<CampaignOverview periodKey={Period} />);

    expect(await screen.findByText('⟦campaign.emptyTitle⟧')).toBeTruthy();
    expect(document.querySelector('[data-fact]')).toBeNull();
  });

  it('документи є, але уваги ніхто не потребує — «Nothing needs attention», а не помилка', async () => {
    mockServer(response({ items: [], matching: 0 }));
    show(<CampaignOverview periodKey={Period} />);

    const empty = await screen.findByTestId('campaign-list-empty');

    expect(empty.textContent).toContain('campaign.att.nothingNeedsAttention');
    expect(screen.queryByRole('alert')).toBeNull();
  });
});

describe('кампанія ★: дія в рядку (B4)', () => {
  it('є право — посилання на документ із періодом; немає — вимкнене «No access» з причиною', async () => {
    mockServer(response());
    show(<CampaignOverview periodKey={Period} />);

    await waitFor(() => expect(shownDocuments()).toEqual(['1', '3', '2']));

    const open = document.querySelector('tr[data-row-key="1"] [data-open-document]') as HTMLAnchorElement;
    expect(open.getAttribute('href')).toBe(`/documents/1?periodKey=${String(Period)}&focusMonth=${String(Period % 100)}`);

    const denied = document.querySelector('tr[data-row-key="2"] [data-no-access]') as HTMLElement;
    expect(denied).not.toBeNull();
    expect(denied.getAttribute('aria-disabled')).toBe('true');
    expect(denied.getAttribute('title')).toContain('campaign.att.noAccessHint');
    expect(denied.getAttribute('href')).toBeNull();
    expect(document.querySelector('tr[data-row-key="2"] [data-open-document]')).toBeNull();
  });
});

describe('кампанія ★: сторінки', () => {
  it('«Load more» бере наступний курсор і дописує рядки; без курсору кнопки немає', async () => {
    const server = mockServer((url) =>
      url.searchParams.get('cursor') === 'c1'
        ? response({ items: [row(4, { attention: 'OnTrack' })], nextCursor: null, matching: 4 })
        : response({ nextCursor: 'c1', matching: 4 }),
    );
    show(<CampaignOverview periodKey={Period} />);

    const more = await screen.findByTestId('campaign-more');
    expect(more.textContent).toContain('shown=3');
    expect(more.textContent).toContain('matching=4');

    fireEvent.click(within(more).getByRole('button'));

    await waitFor(() => expect(shownDocuments()).toEqual(['1', '3', '4', '2']));
    expect(server.urls().at(-1)?.searchParams.get('cursor')).toBe('c1');
    expect(screen.queryByTestId('campaign-more')).toBeNull();
  });
});

describe('кампанія ★: право', () => {
  function me(permissions: string[]): CurrentUserDto {
    return {
      userId: 1,
      userName: 'tester',
      language: 'en',
      permissions,
      denies: [],
      grants: {},
      isSimulation: false,
      simulatedForUserId: null,
      mustChangePassword: false,
    };
  }

  function showGuarded(permissions: string[]): void {
    const client = newClient();
    client.setQueryData(MeQueryKey, me(permissions));

    show(
      <RouteGuard handle={routes.adminCampaign.handle}>
        <CampaignOverviewPage />
      </RouteGuard>,
      client,
    );
  }

  it('без Report.ViewCampaign — відмова з назвою права, і запит кампанії не йде', async () => {
    const server = mockServer(response(), me([]));
    showGuarded([]);

    const denial = await screen.findByRole('alert');

    expect(denial.textContent).toContain('Report.ViewCampaign');
    expect(server.urls()).toHaveLength(0);
  });

  it('з правом — кампанія відкривається', async () => {
    const server = mockServer(response(), me(['Report.ViewCampaign']));
    showGuarded(['Report.ViewCampaign']);

    await waitFor(() => expect(shownDocuments()).toEqual(['1', '3', '2']));
    expect(server.urls().length).toBeGreaterThanOrEqual(1);
  });
});
