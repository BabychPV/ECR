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
  status: 'NotSubmitted',
};

function view(): unknown {
  return {
    projectId: 7,
    projectStatus: 'Active',
    ready: false,
    manualBlockers: [],
    blockers: ['WindowOpen', 'NotSubmitted'],
    autoMarkEnabled: false,
    windowEndsAtUtc: '2027-02-14T19:00:00Z',
    windowClosed: false,
    openPeriodKeys: [],
    documentReopenPeriodKeys: [],
    notSubmittedTotal: 3,
    notSubmitted: [pending],
    // ✎ fx-lifecycle-not-submitted-grouped: групи — усі документи, навіть ті, чиїх рядків немає в обрізаному переліку (DOC-9).
    notSubmittedDocuments: [
      {
        documentId: 70,
        documentName: 'DOC-1',
        count: 2,
        sheets: [{ documentSheetId: 700, sheetCode: 'F1', sheetName: { en: 'Form 1' }, copyOrdinal: 1, periodKeys: [202603, 202604] }],
      },
      {
        documentId: 90,
        documentName: 'DOC-9',
        count: 1,
        sheets: [{ documentSheetId: 900, sheetCode: 'F2', sheetName: { en: 'Form 2' }, copyOrdinal: 2, periodKeys: [202605] }],
      },
    ],
    submittedNotApprovedTotal: 0,
    submittedNotApproved: [],
    waivedSheets: 1,
    recalculationsActive: 0,
    streamSyncsActive: 0,
    waivers: [
      {
        id: 5,
        documentId: 71,
        documentName: 'DOC-2',
        documentSheetId: null,
        sheetCode: null,
        periodKey: null,
        reason: 'Site closed',
        createdByName: 'Admin',
        createdAt: '2026-12-01T00:00:00Z',
      },
    ],
    canWaive: true,
  };
}

function respond(): { calls: { method: string; url: string; body: unknown }[] } {
  const state = { calls: [] as { method: string; url: string; body: unknown }[] };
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
      return json(view());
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
  vi.unstubAllGlobals();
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
    expect(blockerText('NotSubmitted', { notSubmittedTotal: 4, submittedNotApprovedTotal: 0 })).toBe(
      '⟦projects.archiveReadiness.blocker.NotSubmitted (count=4)⟧',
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
      await user.click(await screen.findByRole('button', { name: '⟦projects.archiveReadiness.waive⟧' }));
      const dialog = await screen.findByRole('dialog');
      const confirm = within(dialog).getByRole('button', { name: '⟦projects.archiveReadiness.waiveConfirm⟧' });
      // ⛔ Без причини дія недоступна (сервер теж відмовив би 422).
      expect(confirm.hasAttribute('disabled')).toBe(true);

      await user.click(within(dialog).getByRole('radio', { name: '⟦projects.archiveReadiness.scope.sheetYear (sheet=F1)⟧' }));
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
      await screen.findByRole('button', { name: '⟦projects.archiveReadiness.waive⟧' });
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

      const groups = await screen.findAllByTestId('archive-not-submitted-document');
      expect(groups.map((g) => g.getAttribute('data-document-id'))).toEqual(['70', '90']);
      // Документ — рядок-група з лічильником, а не плоскі рядки «аркуш×місяць».
      expect(within(groups[1] as HTMLElement).getByText(/DOC-9/)).toBeTruthy();
      expect(within(groups[1] as HTMLElement).getByText('⟦projects.archiveReadiness.docCount (count=1)⟧')).toBeTruthy();
      expect(document.querySelectorAll('[data-waive-sheet]')).toHaveLength(0);

      await user.click(within(groups[0] as HTMLElement).getByRole('button', { name: /DOC-1/ }));
      const sheet = await within(groups[0] as HTMLElement).findByTestId('archive-not-submitted-sheet');
      expect(sheet.getAttribute('data-months')).toBe('202603,202604');
      await user.click(within(sheet).getByRole('button', { name: '⟦projects.archiveReadiness.waive⟧' }));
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
});
