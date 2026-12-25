import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { useChatOpenRequests } from '@/features/tableChat/chatStore';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentSheetBanner } from '@/features/documents/DocumentSheetBanner';
import type { DocumentLock } from '@/features/documents/documentLock';
import { testTheme } from '@/test/render';

/**
 * UI-26: банер стану аркуша з контекстом «хто, коли, що далі».
 *
 * ⛔ Хто й коли — лише з журналу ЦЬОГО аркуша; журналу немає — без імені.
 */

const History = [
  // Найновіші перші; подія іншого аркуша з тим самим станом — не наша.
  { action: 'Submit', at: '2026-09-18T08:00:00Z', byDisplayName: 'Other Person', fromState: 'Draft', reason: null, sheetCode: 'HID', stepOrdinal: null, toState: 'Submitted' },
  { action: 'Submit', at: '2026-09-17T08:00:00Z', byDisplayName: 'D. Akhmetova', fromState: 'Draft', reason: null, sheetCode: 'GEN', stepOrdinal: null, toState: 'Submitted' },
  { action: 'Reject', at: '2026-09-16T08:00:00Z', byDisplayName: 'A. Approver', fromState: 'Submitted', reason: 'Fix row 4', sheetCode: 'GEN', stepOrdinal: null, toState: 'Rejected' },
];

const requestedUrls: string[] = [];

function stubHistory(events: unknown[] | 'fail'): void {
  requestedUrls.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      requestedUrls.push(String(input));

      return events === 'fail'
        ? new Response(JSON.stringify({ status: 500 }), { status: 500, headers: { 'Content-Type': 'application/json' } })
        : new Response(JSON.stringify(events), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function show(
  state: string,
  lock: DocumentLock | null,
  canDecide = false,
  sheetCopyId: number | null = null,
  recalculatedAfterSubmission = false,
  part: 'all' | 'chips' | 'alerts' = 'all',
  recalculatedAfterInputClosed = false,
): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentSheetBanner
          documentId={1}
          periodKey={202610}
          sheetCode="GEN"
          sheetCopyId={sheetCopyId}
          state={state}
          lock={lock}
          canDecide={canDecide}
          recalculatedAfterSubmission={recalculatedAfterSubmission}
          inputClosedMark={recalculatedAfterInputClosed ? { periodKey: 202601, kind: null, causePeriodKey: null } : null}
          part={part}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

let openRequests = 0;
function OpenRequests(): null {
  openRequests = useChatOpenRequests();
  return null;
}
/** Скільки разів просили відкрити Discussion (лічильник стора). */
function chatOpenRequestCount(): number {
  render(<OpenRequests />);
  return openRequests;
}

describe('DocumentSheetBanner', () => {
  it('✎ recalc-window: чернетка, перерахована після закриття вводу, — позначка в рядку стану (і поруч із банером закритого періоду)', () => {
    stubHistory([]);
    show('Draft', 'periodClosed', false, null, false, 'all', true);

    expect(document.querySelector('[data-recalculated-after-input-closed]')?.textContent).toContain(
      '⟦sheet.recalculatedAfterInputClosed⟧',
    );
  });

  it('✎ recalc-window: без факту позначки немає; у частині «alerts» її теж немає (вона — у рядку стану)', () => {
    stubHistory([]);
    show('Draft', 'periodClosed');
    expect(document.querySelector('[data-recalculated-after-input-closed]')).toBeNull();

    show('Draft', 'periodClosed', false, null, false, 'alerts', true);
    expect(document.querySelector('[data-recalculated-after-input-closed]')).toBeNull();
  });

  it('поданий аркуш для погоджувача: хто й коли з журналу ЦЬОГО аркуша, і крок «вирішіть»', async () => {
    stubHistory(History);
    show('Submitted', 'sheetSubmitted', true);

    // ✎ doc-head-a2 (макет A″): «хто · коли» коротко; повний заголовок — у `title`; речення-пояснення немає (його кажуть кнопки).
    const banner = await screen.findByText(/document\.head\.whoWhen/);
    // ⛔ Мутаційний доказ: без фільтра за `sheetCode` тут було б «Other Person».
    expect(banner.textContent).toContain('name=D. Akhmetova');
    expect(banner.getAttribute('title')).toContain('document.banner.submittedBy');
    expect(banner.textContent).not.toContain('submittedDecide');
    expect(banner.getAttribute('data-can-decide')).toBe('true');
    expect(banner.getAttribute('data-document-lock')).toBe('sheetSubmitted');
  });

  it('RS: банер копії бере подію САМЕ копії і питає журнал з sheetCopyId; оригінал — без параметра', async () => {
    const copyHistory = [
      // Найновіша подія того ж коду й стану — але оригіналу; копія — нижче.
      { ...History[1], at: '2026-09-19T08:00:00Z', byDisplayName: 'Original Author', sheetCopyId: null },
      { ...History[1], at: '2026-09-18T09:00:00Z', byDisplayName: 'Copy Author', sheetCopyId: 77 },
    ];
    stubHistory(copyHistory);
    show('Submitted', 'sheetSubmitted', true, 77);

    const banner = await screen.findByText(/document\.head\.whoWhen/);
    // ⛔ Мутаційний доказ: без звірки `sheetCopyId` тут було б «Original Author».
    expect(banner.textContent).toContain('name=Copy Author');
    expect(requestedUrls.some((url) => url.includes('/workflow/history?') && url.includes('sheetCopyId=77'))).toBe(true);
  });

  it('RS: банер оригіналу не бере подію копії і не шле sheetCopyId', async () => {
    stubHistory([
      { ...History[1], at: '2026-09-19T08:00:00Z', byDisplayName: 'Copy Author', sheetCopyId: 77 },
      { ...History[1], at: '2026-09-18T09:00:00Z', byDisplayName: 'Original Author', sheetCopyId: null },
    ]);
    show('Submitted', 'sheetSubmitted', true);

    const banner = await screen.findByText(/document\.head\.whoWhen/);
    expect(banner.textContent).toContain('name=Original Author');
    expect(requestedUrls.filter((url) => url.includes('sheetCopyId'))).toEqual([]);
  });

  it('автор подання: той самий «хто · коли», без права рішення (роль каже рядок ролі шапки)', async () => {
    stubHistory(History);
    show('Submitted', 'sheetSubmitted', false);

    const banner = await screen.findByText(/document\.head\.whoWhen/);
    expect(banner.getAttribute('data-can-decide')).toBeNull();
    expect(banner.textContent).not.toContain('submittedWait');
  });

  it('журнал не прочитано — заголовок без вигаданого імені', async () => {
    stubHistory('fail');
    show('Submitted', 'sheetSubmitted', true);

    // ✎ doc-head-a2: імені й дати немає — лише прихований стан для читалки.
    const banner = await screen.findByTestId('document-sheet-banner');
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(banner.textContent).toBe('⟦document.banner.submitted⟧');
    expect(banner.textContent).not.toContain('whoWhen');
  });

  it('відхилений аркуш: причина й що робити далі', async () => {
    stubHistory(History);
    show('Rejected', null);

    await screen.findByText(/document\.banner\.rejectedBy/);
    expect(screen.getByTestId('document-sheet-banner').textContent).toContain('«Fix row 4»');
  });

  it('✎ fx-doc-workflow-ux AC-0 (A-06): повернена в роботу чернетка — банер із причиною; нове подання його знімає; без Reopen банера немає', async () => {
    const returned = { action: 'Reopen', at: '2026-09-19T08:00:00Z', byDisplayName: 'A. Approver', fromState: 'Approved', reason: 'Fix kinds', sheetCode: 'GEN', stepOrdinal: null, toState: 'Draft' };
    stubHistory([returned, ...History]);
    show('Draft', null);

    await screen.findByText(/document\.banner\.returnedBy/);
    const banner = screen.getByTestId('document-sheet-banner');
    expect(banner.getAttribute('data-banner-kind')).toBe('returned');
    // Причина — окремим рядком, а не злитою з кроком «що далі» (AC-5, A-23).
    expect(screen.getByTestId('document-banner-reason').textContent).toContain('«Fix kinds»');
    // ✎ doc-head-a2 (вада 3): «Reply» відкриває Discussion.
    expect(within(banner).getByTestId('document-head-reply').textContent).toBe('⟦document.head.reply⟧');
    cleanup();

    // Пізніша подія (нове подання) — банера немає.
    stubHistory([{ ...History[1], at: '2026-09-20T08:00:00Z' }, returned]);
    show('Draft', null);
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(screen.queryByTestId('document-sheet-banner')).toBeNull();
  });

  it('✎ AC-5 (A-23): банер Rejected відокремлює причину від кроку «що далі»', async () => {
    stubHistory(History);
    show('Rejected', null);

    await screen.findByText(/document\.banner\.rejectedBy/);
    expect(screen.getByTestId('document-banner-reason').textContent).toContain('«Fix row 4»');
  });

  it('ширша причина (закритий період) — старий банер без контексту аркуша', () => {
    stubHistory(History);
    show('Submitted', 'periodClosed', true);

    expect(screen.queryByTestId('document-sheet-banner')).toBeNull();
    expect(document.querySelector('[data-document-lock="periodClosed"]')).not.toBeNull();
  });

  it('чернетка без блокування — банера немає', () => {
    stubHistory(History);
    show('Draft', null);

    expect(screen.queryByRole('status')).toBeNull();
  });

  it('doc-head-a2: поданий аркуш — компактний «хто · коли» (не Alert, не кнопка-ⓘ); частина `chips`', async () => {
    stubHistory(History);
    show('Submitted', 'sheetSubmitted', false, null, false, 'chips');

    const chip = await screen.findByText(/document\.head\.whoWhen/);
    expect(chip.closest('button')).toBeNull();
    const banner = screen.getByTestId('document-sheet-banner');
    expect(banner.getAttribute('data-sheet-state-chip')).toBe('Submitted');
    expect(document.querySelector('.mantine-Alert-root')).toBeNull();
  });

  it('DOCUX L8: частини — чип лише в `chips`, «Rejected» з причиною — лише в `alerts`', async () => {
    stubHistory(History);
    show('Submitted', 'sheetSubmitted', false, null, false, 'alerts');
    expect(screen.queryByTestId('document-sheet-banner')).toBeNull();
    cleanup();

    show('Rejected', null, false, null, false, 'chips');
    expect(screen.queryByTestId('document-sheet-banner')).toBeNull();
    cleanup();

    show('Rejected', null, false, null, false, 'alerts');
    expect((await screen.findByTestId('document-sheet-banner')).className).toContain('ecr-head-callout');
  });

  it('doc-head-a2 (вада 3): повернення — рядок із причиною і «Reply», що відкриває Discussion', async () => {
    stubHistory(History);
    show('Rejected', null);
    await screen.findByTestId('document-banner-reason');
    const before = chatOpenRequestCount();
    fireEvent.click(screen.getByTestId('document-head-reply'));
    expect(chatOpenRequestCount()).toBe(before + 1);
  });
});

