import { describe, it, expect, vi, afterEach } from 'vitest';
import { configure, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ArchiveReadinessPanel, blockerText } from '@/features/projects/ArchiveReadinessPanel';
import { waiverRequest, type ArchivePendingSheet } from '@/features/projects/archiveReadinessApi';
import { testTheme } from '@/test/render';

/**
 * ✎ project-window (етап 7, §10.1–10.2): панель готовності року — перешкоди словами, дія «не подається» з причиною й
 * обсягом (аркуш/документ × місяць/рік), скасування зняття.
 */

configure({ asyncUtilTimeout: 20_000 });

const Slow = 120_000;

const pending: ArchivePendingSheet = {
  documentId: 70,
  documentName: 'DOC-1',
  documentSheetId: 700,
  sheetCode: 'F1',
  sheetName: { en: 'Form 1' },
  copyOrdinal: 1,
  periodKey: 202603,
  status: 'Draft',
};

/** ✎ fx-pending-sheet-dangling-dot: подані-непогоджені рядки, якщо тест їх задає (інакше перелік порожній). */
let submittedPending: ArchivePendingSheet[] = [];

/** Sheets that hold the year and that the reader doesn't see: returned, submitted. */
let notNamed: [number, number] = [0, 0];

/** ✎ fx-waivers-sheet-name: перелік зняттів, якщо тест його задає (інакше одне зняття всього документа). */
let waiverRows: unknown[] | null = null;

function view(): unknown {
  return {
    projectId: 7,
    projectStatus: 'Active',
    ready: false,
    manualBlockers: [],
    blockers: ['WindowOpen', 'Returned'],
    autoMarkEnabled: false,
    windowEndsAtUtc: '2027-02-14T19:00:00Z',
    windowClosed: false,
    openPeriodKeys: [],
    documentReopenPeriodKeys: [],
    returnedTotal: 3,
    returned: [pending],
    // ✎ fx-lifecycle-not-submitted-grouped: групи — усі документи, навіть ті, чиїх рядків немає в обрізаному переліку (DOC-9).
    // ✎ огляд #1257: у відповіді панелі — лише рядок на документ; аркуші — запитом відкритої групи (documentSheets нижче).
    returnedDocuments: [
      { documentId: 70, documentName: 'DOC-1', count: 3, rejectedCount: 1 },
      { documentId: 90, documentName: 'DOC-9', count: 1, rejectedCount: 0 },
    ],
    submittedNotApprovedTotal: submittedPending.length + notNamed[1],
    returnedNotNamed: notNamed[0],
    submittedNotNamed: notNamed[1],
    submittedNotApproved: submittedPending,
    waivedSheets: 1,
    recalculationsActive: 0,
    streamSyncsActive: 0,
    waivers: waiverRows ?? [
      {
        id: 5,
        documentId: 71,
        documentName: 'DOC-2',
        documentSheetId: null,
        sheetCode: null,
        sheetName: {},
        copyOrdinal: 1,
        periodKey: null,
        reason: 'Site closed',
        createdByName: 'Admin',
        createdAt: '2026-12-01T00:00:00Z',
      },
    ],
    canWaive: true,
  };
}

/** Аркуші групи: DOC-1 — F1 (березень, квітень) і F3 (червень, повернений); DOC-9 — копія F2 (травень). */
const documentSheets: Record<string, unknown> = {
  '70': {
    documentId: 70,
    documentName: 'DOC-1',
    sheets: [
      { documentSheetId: 700, sheetCode: 'F1', sheetName: { en: 'Form 1' }, copyOrdinal: 1, periodKeys: [202603, 202604], rejectedPeriodKeys: [] },
      { documentSheetId: 701, sheetCode: 'F3', sheetName: { en: 'Form 3' }, copyOrdinal: 1, periodKeys: [202606], rejectedPeriodKeys: [202606] },
    ],
  },
  '90': {
    documentId: 90,
    documentName: 'DOC-9',
    sheets: [{ documentSheetId: 900, sheetCode: 'F2', sheetName: {}, copyOrdinal: 2, periodKeys: [202605], rejectedPeriodKeys: [] }],
  },
};

function respond(): { calls: { method: string; url: string; body: unknown }[]; gets: string[] } {
  const state = { calls: [] as { method: string; url: string; body: unknown }[], gets: [] as string[] };
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      const json = (body: unknown, code = 200): Response =>
        new Response(JSON.stringify(body), { status: code, headers: { 'Content-Type': 'application/json' } });
      if (method !== 'GET') {
        state.calls.push({ method, url, body: init?.body === undefined ? null : JSON.parse(String(init.body)) });
        return method === 'DELETE' ? new Response(null, { status: 204 }) : json({ id: 6 }, 201);
      }
      state.gets.push(url);
      const group = /\/archive-readiness\/returned\/(\d+)$/.exec(url);
      return json(group === null ? view() : documentSheets[group[1] ?? '']);
    }),
  );
  return state;
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <ArchiveReadinessPanel projectId={7} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  submittedPending = [];
  notNamed = [0, 0];
  waiverRows = null;
  vi.unstubAllGlobals();
});

describe('sheets the reader does not see', () => {
  it(
    'are counted in one neutral line, and not once more under the list',
    async () => {
      submittedPending = [{ ...pending, documentSheetId: 730, status: 'Submitted' }];
      notNamed = [1, 2];
      respond();
      show();

      expect(await screen.findByText('⟦projects.archiveReadiness.notNamed (count=3)⟧')).toBeTruthy();
      expect(document.querySelector('[data-archive-ready]')).toBeNull();
      expect(document.body.textContent).not.toContain('projects.archiveReadiness.more');
    },
    Slow,
  );

  it(
    'no such sheets - no line',
    async () => {
      respond();
      show();

      await screen.findByText('DOC-1');
      expect(document.querySelector('[data-archive-not-named]')).toBeNull();
    },
    Slow,
  );
});

describe('waiverRequest', () => {
  it('обсяг визначає рядок складу й період запиту', () => {
    expect(waiverRequest(pending, 'sheetMonth', ' r ')).toEqual({
      documentId: 70,
      documentSheetId: 700,
      periodKey: 202603,
      reason: 'r',
    });
    expect(waiverRequest(pending, 'sheetYear', 'r')).toMatchObject({ documentSheetId: 700, periodKey: null });
    expect(waiverRequest(pending, 'documentMonth', 'r')).toMatchObject({ documentSheetId: null, periodKey: 202603 });
    expect(waiverRequest(pending, 'documentYear', 'r')).toMatchObject({ documentSheetId: null, periodKey: null });
  });
});

describe('blockerText', () => {
  it('кількість — у тексті перешкоди', () => {
    expect(blockerText('Returned', { returnedTotal: 4, submittedNotApprovedTotal: 0 })).toBe(
      '⟦projects.archiveReadiness.blocker.Returned (count=4)⟧',
    );
  });
});

describe('ArchiveReadinessPanel', () => {
  it(
    '«не подається»: причина обов’язкова, POST з обраним обсягом',
    async () => {
      const state = respond();
      const user = userEvent.setup();
      show();

      expect(await screen.findByText('⟦projects.archiveReadiness.blocker.WindowOpen⟧')).toBeTruthy();
      await user.click(await screen.findByRole('button', { name: /DOC-1/ }));
      await user.click((await screen.findAllByRole('button', { name: '⟦projects.archiveReadiness.waive⟧' }))[0] as HTMLElement);
      const dialog = await screen.findByRole('dialog');
      const confirm = within(dialog).getByRole('button', { name: '⟦projects.archiveReadiness.waiveConfirm⟧' });
      // ⛔ Без причини дія недоступна (сервер теж відмовив би 422).
      expect(confirm.hasAttribute('disabled')).toBe(true);

      await user.click(within(dialog).getByRole('radio', { name: '⟦projects.archiveReadiness.scope.sheetYear (sheet=Form 1)⟧' }));
      await user.type(within(dialog).getByRole('textbox'), 'Unit idle all year');
      await user.click(confirm);

      await waitFor(() =>
        expect(state.calls).toEqual([
          {
            method: 'POST',
            url: '/api/v1/projects/7/sheet-waivers',
            body: { documentId: 70, documentSheetId: 700, periodKey: null, reason: 'Unit idle all year' },
          },
        ]),
      );
    },
    Slow,
  );

  it(
    'колонки дій без назви не мають кнопки сортування (axe button-name, fg5 e2e)',
    async () => {
      respond();
      show();

      await userEvent.setup().click(await screen.findByRole('button', { name: /DOC-1/ }));
      await screen.findAllByRole('button', { name: '⟦projects.archiveReadiness.waive⟧' });
      expect(document.querySelector('button[data-sort-key="action"]')).toBeNull();
      expect(document.querySelector('button[data-sort-key="revoke"]')).toBeNull();
    },
    Slow,
  );
  it(
    'не подане згруповано за документом: кожен документ (і поза обрізаним переліком), аркуш із місяцями, зняття вибраного місяця',
    async () => {
      const state = respond();
      const user = userEvent.setup();
      show();

      const groups = await screen.findAllByTestId('archive-returned-document');
      expect(groups.map((g) => g.getAttribute('data-document-id'))).toEqual(['70', '90']);
      // Документ — рядок-група з лічильником, а не плоскі рядки «аркуш×місяць».
      expect(within(groups[1] as HTMLElement).getByText(/DOC-9/)).toBeTruthy();
      expect(within(groups[1] as HTMLElement).getByText('⟦projects.archiveReadiness.docCount (count=1)⟧')).toBeTruthy();
      expect(document.querySelectorAll('[data-waive-sheet]')).toHaveLength(0);
      // Аркуші не приходять, доки групу не відкрито (огляд #1257: 200 документів — жодного запиту аркушів).
      expect(state.gets.filter((u) => u.includes('/returned/'))).toEqual([]);

      await user.click(within(groups[0] as HTMLElement).getByRole('button', { name: /DOC-1/ }));
      const sheet = (await within(groups[0] as HTMLElement).findAllByTestId('archive-returned-sheet'))[0] as HTMLElement;
      expect(state.gets.filter((u) => u.includes('/returned/'))).toEqual(['/api/v1/projects/7/archive-readiness/returned/70']);
      expect(sheet.getAttribute('data-months')).toBe('202603,202604');
      await user.click(await within(sheet).findByRole('button', { name: '⟦projects.archiveReadiness.waive⟧' }));
      const dialog = await screen.findByRole('dialog');
      await user.click(within(dialog).getByRole('radio', { name: /scope\.sheetMonth/ }));
      await user.selectOptions(within(dialog).getByRole('combobox', { name: '⟦projects.archiveReadiness.month⟧' }), '202604');
      await user.type(within(dialog).getByRole('textbox', { name: /reason/ }), 'Idle in April');
      await user.click(within(dialog).getByRole('button', { name: '⟦projects.archiveReadiness.waiveConfirm⟧' }));

      await waitFor(() =>
        expect(state.calls).toEqual([
          {
            method: 'POST',
            url: '/api/v1/projects/7/sheet-waivers',
            body: { documentId: 70, documentSheetId: 700, periodKey: 202604, reason: 'Idle in April' },
          },
        ]),
      );
    },
    Slow,
  );

  it(
    'знятий аркуш можна знову чекати: DELETE свого зняття',
    async () => {
      const state = respond();
      const user = userEvent.setup();
      show();

      await user.click(await screen.findByRole('button', { name: '⟦projects.archiveReadiness.revoke⟧' }));
      await waitFor(() =>
        expect(state.calls).toEqual([{ method: 'DELETE', url: '/api/v1/projects/7/sheet-waivers/5', body: null }]),
      );
    },
    Slow,
  );

  it(
    'повернене лишається поверненим (огляд #1257): лічильник групи, позначка місяця; документ×місяць пропонує місяці документа',
    async () => {
      const state = respond();
      const user = userEvent.setup();
      show();

      const groups = await screen.findAllByTestId('archive-returned-document');
      expect(within(groups[0] as HTMLElement).getByText('⟦projects.archiveReadiness.docRejected (count=1)⟧')).toBeTruthy();
      // Аркуш без назви в каталозі — лише код копії, без висячого «·».
      await user.click(within(groups[1] as HTMLElement).getByRole('button', { name: /DOC-9/ }));
      expect(await within(groups[1] as HTMLElement).findByText('F2 #2')).toBeTruthy();
      expect(groups[1]?.querySelector('[data-archive-rejected]')).toBeNull();

      await user.click(within(groups[0] as HTMLElement).getByRole('button', { name: /DOC-1/ }));
      const sheets = await within(groups[0] as HTMLElement).findAllByTestId('archive-returned-sheet');
      const f3 = sheets[1] as HTMLElement;
      expect(f3.getAttribute('data-rejected-months')).toBe('202606');
      expect(within(f3).getByText(/⟦status\.sheet\.Rejected⟧/)).toBeTruthy();
      expect(within(sheets[0] as HTMLElement).queryByText(/⟦status\.sheet\.Rejected⟧/)).toBeNull();

      // Документ×місяць: місяці всього документа (F1 березень–квітень і F3 червень), не лише аркуша, з якого відкрито.
      await user.click(await within(sheets[0] as HTMLElement).findByRole('button', { name: '⟦projects.archiveReadiness.waive⟧' }));
      const dialog = await screen.findByRole('dialog');
      await user.click(within(dialog).getByRole('radio', { name: /scope\.documentMonth/ }));
      const picker = within(dialog).getByRole('combobox', { name: '⟦projects.archiveReadiness.month⟧' });
      expect(within(picker).getAllByRole('option').map((o) => (o as HTMLOptionElement).value)).toEqual(['202603', '202604', '202606']);
      await user.selectOptions(picker, '202606');
      // Назад на аркуш×місяць: червня в аркуші F1 немає — вибір повертається на місяць аркуша.
      await user.click(within(dialog).getByRole('radio', { name: /scope\.sheetMonth/ }));
      expect(
        within(within(dialog).getByRole('combobox', { name: '⟦projects.archiveReadiness.month⟧' })).getAllByRole('option').map((o) => (o as HTMLOptionElement).value),
      ).toEqual(['202603', '202604']);
      expect((within(dialog).getByRole('combobox', { name: '⟦projects.archiveReadiness.month⟧' }) as HTMLSelectElement).value).toBe('202603');
      await user.click(within(dialog).getByRole('radio', { name: /scope\.documentMonth/ }));
      await user.selectOptions(within(dialog).getByRole('combobox', { name: '⟦projects.archiveReadiness.month⟧' }), '202606');
      await user.type(within(dialog).getByRole('textbox', { name: /reason/ }), 'Site idle in June');
      await user.click(within(dialog).getByRole('button', { name: '⟦projects.archiveReadiness.waiveConfirm⟧' }));

      await waitFor(() =>
        expect(state.calls).toEqual([
          {
            method: 'POST',
            url: '/api/v1/projects/7/sheet-waivers',
            body: { documentId: 70, documentSheetId: null, periodKey: 202606, reason: 'Site idle in June' },
          },
        ]),
      );
    },
    Slow,
  );
  it(
    'подані-непогоджені: аркуш без назви - лише код, роздільник «·» тільки між непорожніми частинами (b77 MED-1)',
    async () => {
      submittedPending = [
        { ...pending, documentSheetId: 710, sheetCode: 'S03_UNNAMED', sheetName: {}, status: 'Submitted' },
        { ...pending, documentSheetId: 711, sheetCode: 'S04', sheetName: { en: '   ' }, copyOrdinal: 2, status: 'Submitted' },
      ];
      respond();
      show();

      expect(await screen.findByText('S03_UNNAMED')).toBeTruthy();
      expect(screen.getByText('S04 #2')).toBeTruthy();
      const text = document.body.textContent ?? '';
      expect(/S03_UNNAMED\s*·/.test(text)).toBe(false);
    },
    Slow,
  );  it(
    'подані-непогоджені: колонка аркуша - локалізована назва (різні аркуші), код лише в підказці й як запас (fx-lifecycle-sheet-name)',
    async () => {
      submittedPending = [
        { ...pending, documentSheetId: 720, sheetCode: 'S03_STATIONARY_EQUIPMENT', sheetName: { en: 'Stationary Equipment', ru: 'Стационарное оборудование' }, status: 'Submitted' },
        { ...pending, documentSheetId: 721, sheetCode: 'S1', sheetName: { en: 'Fuel Combustion' }, copyOrdinal: 2, status: 'Submitted' },
        { ...pending, documentSheetId: 722, sheetCode: 'S9_NONAME', sheetName: {}, status: 'Submitted' },
      ];
      respond();
      show();

      const first = await screen.findByText('Stationary Equipment');
      expect(first.getAttribute('title')).toBe('S03_STATIONARY_EQUIPMENT');
      const second = screen.getByText('Fuel Combustion #2');
      expect(second.getAttribute('title')).toBe('S1 #2');
      expect(screen.getByText('S9_NONAME')).toBeTruthy();
      const text = document.body.textContent ?? '';
      expect(text.includes('S03_STATIONARY_EQUIPMENT')).toBe(false);
      expect(text.includes('S1 #2')).toBe(false);
    },
    Slow,
  );
  it(
    'зняття: колонка аркуша - локалізована назва (два різні аркуші), код у підказці й запасом (fx-waivers-sheet-name)',
    async () => {
      const base = { documentId: 71, documentName: 'DOC-2', periodKey: 202603, reason: 'Idle', createdByName: 'Admin', createdAt: '2026-12-01T00:00:00Z' };
      waiverRows = [
        { ...base, id: 11, documentSheetId: 800, sheetCode: 'S03_STATIONARY_EQUIPMENT', sheetName: { en: 'Stationary Equipment' }, copyOrdinal: 1 },
        { ...base, id: 12, documentSheetId: 801, sheetCode: 'S1', sheetName: { en: 'Fuel Combustion' }, copyOrdinal: 2 },
        { ...base, id: 13, documentSheetId: 802, sheetCode: 'S9_NONAME', sheetName: {}, copyOrdinal: 1 },
      ];
      respond();
      show();

      const first = await screen.findByText('Stationary Equipment');
      expect(first.getAttribute('title')).toBe('S03_STATIONARY_EQUIPMENT');
      const second = screen.getByText('Fuel Combustion #2');
      expect(second.getAttribute('title')).toBe('S1 #2');
      expect(screen.getByText('S9_NONAME')).toBeTruthy();
      const text = document.body.textContent ?? '';
      expect(text.includes('S03_STATIONARY_EQUIPMENT')).toBe(false);
    },
    Slow,
  );
});
