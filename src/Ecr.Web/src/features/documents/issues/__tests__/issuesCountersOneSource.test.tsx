import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { testTheme } from '@/test/render';
import { lockedMonthKey } from '@/features/calculationIssues/lockedMonths';
import { SheetFillSummary } from '../../SheetFillSummary';
import type { TableStatus } from '../../api';
import { validationToastFor } from '../../validationToast';
import { buildDocumentIssues, issueSummary, issueTotals, type DocumentIssues, type IssueNames } from '../documentIssuesModel';
import { issueErrorsKey } from '../issueErrorsKey';
import { IssuesPanel } from '../IssuesPanel';

const openIssues = vi.hoisted(() => vi.fn());
vi.mock('@/features/documents/notices/useOpenStatus', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/documents/notices/useOpenStatus')>()),
  requestIssuesTab: openIssues,
}));

/**
 * ✎ fx-issues-counters-1215 (людина, live b74, P1-V9-0001): на одному екрані тост «Data rules: no errors. Issues still lists
 * 24 error(s)», кнопка «0 on this sheet · 49 in document», інспектор «This sheet (0) — Nothing to fix» і червона «!» біля
 * «fully filled: 0» без пояснення. Числа брались з ОДНІЄЇ моделі, але з різними областями (аркуш / документ) і різними
 * фільтрами (усе / лише помилки поза правилами), і жодне не називало свою область.
 *
 * Правило: один підрахунок (`issueSummary`) з явною областю для тосту, кнопки, вкладок і «!»; тост не каже «немає
 * помилок», коли в його області помилки є; «!» має назву, підказку й веде в Issues; порожній «This sheet» поданого місяця
 * пояснює, чому порожні входи не рахуються.
 *
 * Параметризовано: форма випадку людини (річний документ, поданий січень, на аркуші 0, у документі 24 помилки + 25
 * попереджень) та інший шаблон/аркуш з обов'язковими колонками й інший період (липень, місяць не поданий).
 * ⛔ Без фіксу червоні: немає `issueSummary`/`validationToastFor`, «!» — бейдж без назви, порожній аркуш мовчить про подання.
 */

function table(sheetCode: string, sheetOrdinal: number, tableDefId: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode,
    sheetCopyId: null,
    sheetDefId: sheetOrdinal + 1,
    sheetNameL10n: { values: { en: `Sheet ${sheetCode}` } },
    sheetOrdinal,
    tableCode: `T${String(tableDefId)}`,
    tableDefId,
    tableInstanceId: tableDefId * 10,
    tableNameL10n: { values: { en: `Table ${String(tableDefId)}` } },
    tableOrdinal: 0,
  } as DocumentTableDto;
}

const names: IssueNames = {
  rowName: (_instance, rowKey) => `row ${rowKey}`,
  columnName: (_instance, columnCode) => `Col ${columnCode}`,
};

const finding = (tableDefId: number, rowKey: string, partial: Partial<ValidationFindingDto> = {}): ValidationFindingDto => ({
  severity: 'Error',
  ruleCode: 'CAP',
  message: 'Value is over the cap',
  tableDefId,
  rowKey,
  columnCode: 'C1',
  blocksSave: false,
  ...partial,
});

const keys = (prefix: string, count: number): string[] => Array.from({ length: count }, (_, index) => `${prefix}${String(index + 1)}`);

interface Case {
  readonly name: string;
  readonly periodKey: number;
  readonly yearLayout: boolean;
  readonly tables: readonly DocumentTableDto[];
  readonly active: DocumentTableDto;
  readonly messages: readonly ValidationFindingDto[];
  /** Місяць активного аркуша подано (робочий процес) — порожні входи не рахуються. */
  readonly locked: boolean;
}

const human = (() => {
  const active = table('EQUIPMENT', 3, 31);
  const utility = table('UTILITY', 9, 94);
  const process = table('PROCESS', 10, 125);

  return {
    name: 'випадок людини: поданий січень, на аркуші 0, у документі 24 помилки й 25 попереджень',
    periodKey: 202601,
    yearLayout: true,
    tables: [active, utility, process],
    active,
    messages: [
      ...keys('U', 24).map((rowKey) => finding(utility.tableDefId, rowKey, { periodKey: 202612 } as Partial<ValidationFindingDto>)),
      ...keys('P', 25).map((rowKey) => finding(process.tableDefId, rowKey, { severity: 'Warning', ruleCode: 'HRS' })),
    ],
    locked: true,
  } satisfies Case;
})();

const other = (() => {
  const active = table('WATER', 7, 71);
  const dust = table('DUST', 6, 61);

  return {
    name: 'інший шаблон/аркуш з обов’язковими колонками, липень (не поданий): 2 обов’язкові на аркуші + 3 помилки деінде',
    periodKey: 202607,
    yearLayout: false,
    tables: [dust, active],
    active,
    messages: [
      ...keys('W', 2).map((rowKey) => finding(active.tableDefId, rowKey, { ruleCode: 'ECR-CELL-0422', columnCode: 'METER', message: 'Meter is required' })),
      finding(active.tableDefId, 'W9', { severity: 'Warning', ruleCode: 'HRS' }),
      ...keys('D', 3).map((rowKey) => finding(dust.tableDefId, rowKey)),
    ],
    locked: false,
  } satisfies Case;
})();

function build(c: Case): DocumentIssues {
  return buildDocumentIssues({
    tables: c.tables,
    periodKey: c.periodKey,
    yearLayout: c.yearLayout,
    messages: c.messages,
    calc: [],
    needsInput: [],
    attention: [],
    edited: new Set(),
    names,
    lockedMonths: c.locked ? new Set([lockedMonthKey(c.active.tableDefId, c.periodKey)]) : new Set(),
  });
}

/** Очікуване — незалежно від тестованого коду: сума пунктів моделі за областю й рівнем. */
function expected(issues: DocumentIssues, sheetKey: string): { sheet: { errors: number; warnings: number }; document: { errors: number; warnings: number } } {
  const sum = (onSheet: boolean, severity: 'error' | 'warning'): number =>
    issues.items.filter((item) => item.severity === severity && (!onSheet || item.sheetKey === sheetKey)).reduce((total, item) => total + item.count, 0);

  return {
    sheet: { errors: sum(true, 'error'), warnings: sum(true, 'warning') },
    document: { errors: sum(false, 'error'), warnings: sum(false, 'warning') },
  };
}

function statusRespond(documentId: number, periodKey: number): void {
  const tables: TableStatus[] = [
    { tableDefId: 1, sheetCode: 'S1', filledCells: 1, inputCells: 4, isClosed: false, rowCount: 2, errorCount: 1, warningCount: 0 } as TableStatus,
  ];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (!url.includes(`/api/v1/documents/${String(documentId)}/tables/status?periodKey=${String(periodKey)}`)) throw new Error(`Немає мока для ${url}`);

      return new Response(JSON.stringify(tables), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  openIssues.mockClear();
});

describe.each([human, other])('fx-issues-counters: $name', (c) => {
  const issues = build(c);
  const sheetKey = c.active.sheetCode;
  const want = expected(issues, sheetKey);

  it('AC-2: один підрахунок з явною областю — тост, кнопка, вкладки', () => {
    const summary = issueSummary(issues, sheetKey);

    expect(summary.sheet).toMatchObject(want.sheet);
    expect(summary.document).toMatchObject(want.document);
    // Кнопка і вкладки — те саме джерело.
    const totals = issueTotals(issues, sheetKey);
    expect(totals.document).toBe(summary.document.errors + summary.document.warnings);
    expect(totals.sheet).toBe(summary.sheet.errors + summary.sheet.warnings);
    expect(totals.documentErrors).toBe(summary.document.errors);
    expect(totals.sheetErrors).toBe(summary.sheet.errors);
  });

  it('AC-2: тост називає обидві області й не каже «немає помилок», коли в документі помилки є', () => {
    const toast = validationToastFor(issueSummary(issues, sheetKey), `Sheet ${sheetKey}`);

    expect(want.document.errors).toBeGreaterThan(0);
    expect(toast.color).toBe('statusError');
    expect(toast.key).toBe('document.validation.summaryErrors');
    expect(toast.key).not.toBe('document.validation.issuesErrors');
    expect(toast.params).toMatchObject({
      errors: want.document.errors,
      warnings: want.document.warnings,
      sheetErrors: want.sheet.errors,
      sheetWarnings: want.sheet.warnings,
      sheet: `Sheet ${sheetKey}`,
    });
    expect(toast.offerIssues).toBe(true);
  });

  it('AC-3: «!» шапки — кнопка з назвою (число й область) і підказкою, веде в Issues', async () => {
    const documentId = 7;
    statusRespond(documentId, c.periodKey);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(issueErrorsKey(documentId, c.periodKey), issueSummary(issues, sheetKey));
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <SheetFillSummary documentId={documentId} periodKey={c.periodKey} />
        </QueryClientProvider>
      </MantineProvider>,
    );

    const dot = await waitFor(() => screen.getByTestId('sheet-fill-error-dot'));
    expect(dot.tagName).toBe('BUTTON');
    expect(dot.textContent ?? '').toContain(`count=${String(want.document.errors)}`);
    const hint = Array.from(document.querySelectorAll('[data-hint-text]'), (node) => node.textContent ?? '').find((text) => text.includes('document.issueErrors')) ?? '';
    expect(hint).toContain('document.issueErrors.hint');
    expect(hint).toContain(`errors=${String(want.document.errors)}`);
    expect(hint).toContain(`sheetErrors=${String(want.sheet.errors)}`);

    fireEvent.click(dot);
    expect(openIssues).toHaveBeenCalledTimes(1);
  });

  it('AC-0: порожній «This sheet» пояснює подання місяця і веде до решти документа', () => {
    if (want.sheet.errors + want.sheet.warnings > 0) {
      // Аркуш має свої пункти — порожнього стану немає; область «This sheet» показує саме їх.
      render(
        <MantineProvider theme={testTheme}>
          <IssuesPanel issues={issues} totals={issueTotals(issues, sheetKey)} activeSheet={sheetKey} activeSheetName={`Sheet ${sheetKey}`} lockedSheet={c.locked} onGo={() => undefined} onSplit={() => undefined} checkedPeriod="July 2026" checkedAt={null} />
        </MantineProvider>,
      );
      expect(document.querySelector('[data-issues-scope]')?.getAttribute('data-issues-scope')).toBe('sheet');
      expect(document.querySelector('[data-issues-sheet-locked]')).toBeNull();
      return;
    }

    render(
      <MantineProvider theme={testTheme}>
        <IssuesPanel issues={issues} totals={issueTotals(issues, sheetKey)} activeSheet={sheetKey} activeSheetName={`Sheet ${sheetKey}`} lockedSheet={c.locked} onGo={() => undefined} onSplit={() => undefined} checkedPeriod="Year 2026" checkedAt={null} />
      </MantineProvider>,
    );
    // Людина обрала «This sheet» — бачить пояснення, а не голе «Nothing to fix».
    fireEvent.click(screen.getByText(/inspector\.issues\.scopeSheet/));
    expect(document.querySelector('[data-issues-empty="sheet"]')).not.toBeNull();
    expect(document.querySelector('[data-issues-sheet-locked]')).not.toBeNull();
    const still = document.querySelector('[data-issues-document-still]');
    expect(still?.textContent ?? '').toContain(`errors=${String(want.document.errors)}`);
    fireEvent.click(screen.getByRole('button', { name: /inspector\.issues\.showDocument/ }));
    expect(document.querySelector('[data-issues-scope]')?.getAttribute('data-issues-scope')).toBe('document');
  });
});
