import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { issue, table } from '@/features/calculationIssues/__tests__/fixtures';
import { useStatusRequests, type InspectorRequest } from '@/features/documents/notices/useOpenStatus';
import { CalculationResultsPanel } from '@/features/methodologies/CalculationResultsPanel';
import { testTheme } from '@/test/render';

/**
 * ✎ 10.11 (doc 95, P1-V9-0093): row T3_00 was rejected by a category rule, and the panel said only
 * "Calculation results · none" — without a reason and without navigation. Now the header counts the rows the calculation did not take, and
 * the body leads to Issues, where each row opens the cell that must be filled in.
 *
 * ✎ F30: "No numbers for this period … not recalculated yet" stood beside "rows not calculated: 2", so the two contradicted each
 * other, and the rows were a number only. The panel now names the table, the row and the reason, and the empty state agrees with them.
 *
 * Mutation: remove `notCalculated` from the header — the first test turns red; do not ask for Issues — the link test.
 */

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

const rejected = {
  detectedAt: '2026-11-10T16:36:00Z',
  kind: 'CategoryRuleRejected',
  methodologyCode: 'ECW_C05_01',
  rowKey: '2ac8045f',
  rowNumber: 1,
  sheetCopyId: null,
  tableCode: 'T3_00',
  ruleCode: 'R_C05_01_01',
  columns: [{ code: 'Land_OverhauledEnginesRef', nameL10n: { values: { en: 'Overhauled engines' } } }],
};

/** Handed over as one object: the panel names the tables by the document's own list. */
const panel = { documentId: 95, periodKey: 202610, tables: [table(1, 'Unit 400'), table(2, 'Unit 430')] };

/** Stands in for the inspector: it opens the tab the panel asks for. */
function Inspector({ onOpen }: { readonly onOpen: (tab: InspectorRequest) => void }): null {
  useStatusRequests(onOpen);

  return null;
}

function show(items: unknown[], onOpen: (tab: InspectorRequest) => void = vi.fn()): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';
      if (path.endsWith('/calculation-issues')) return json({ items });
      if (path.endsWith('/calculation-results')) return json([]);

      return json([]);
    }),
  );

  render(
    <MantineProvider theme={testTheme}>
      <Inspector onOpen={onOpen} />
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <CalculationResultsPanel {...panel} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('CalculationResultsPanel — рядки, які розрахунок не взяв (10.11)', () => {
  beforeEach(() => {
    window.localStorage.setItem('ecr.calcResults.collapsed', '0');
  });
  afterEach(() => {
    window.localStorage.clear();
    vi.unstubAllGlobals();
  });

  it('«none» більше не мовчить: заголовок називає кількість рядків, не взятих у розрахунок', async () => {
    show([rejected, { ...rejected, methodologyCode: 'ECW_C05_02' }]);

    // One row rejected by two methodologies is one row.
    await waitFor(() =>
      expect(screen.getByTestId('calc-results-not-calculated-count').textContent).toBe(
        '· ⟦documents.calculationResultsNotCalculated (count=1)⟧',
      ),
    );
    expect(screen.getByTestId('calc-results-count').textContent).toBe('· ⟦documents.calculationResultsNone⟧');
    expect(screen.getByTestId('calc-results-not-calculated').textContent).toContain(
      '⟦documents.calculationResultsNotCalculatedHint (count=1)⟧',
    );
  });

  /** The place the link used to look for is not on the page of the document: the click did nothing. */
  it('the link opens Issues, where every row leads to its cell', async () => {
    const onOpen = vi.fn();
    show([rejected], onOpen);

    await userEvent.click(await screen.findByTestId('calc-results-not-calculated-link'));

    expect(onOpen).toHaveBeenCalledExactlyOnceWith('issues');
  });

  /** Mutation: count without the names again — the group is missing. */
  it('names the table, the row, the reason and the next step instead of the number alone', async () => {
    show([{ ...rejected, tableCode: 'T1' }, issue(2, 3), issue(2, 4)]);

    const groups = (await screen.findAllByTestId('calc-results-reason')).map((group) => group.textContent ?? '');
    expect(groups).toHaveLength(2);
    expect(groups[0]).toContain('document.rejectedRows.group (table=Sheet · Unit 400, rows=');
    expect(groups[0]).toContain(
      '⟦document.rejectedRows.rowFill (row=1, rule=R_C05_01_01, columns=«Overhauled engines»)⟧',
    );
    expect(groups[0]).toContain('⟦document.rejectedRows.hint⟧');
    expect(groups[1]).toContain('document.unmatchedRows.group (table=Sheet · Unit 430, rows=');
    expect(groups[1]).toContain('⟦document.unmatchedRows.row (row=3)⟧; ⟦document.unmatchedRows.row (row=4)⟧');
    expect(groups[1]).toContain('⟦document.unmatchedRows.hint⟧');
  });

  it('a long list is short here and says how much more there is', async () => {
    show([1, 2, 3, 4].flatMap((ordinal) => [1, 2, 3, 4, 5, 6, 7].map((row) => issue(ordinal, row))));

    const groups = await screen.findAllByTestId('calc-results-reason');
    expect(groups).toHaveLength(3);
    expect(groups[0]?.textContent).toContain('⟦document.unmatchedRows.row (row=5)⟧; ⟦document.unmatchedRows.more (count=2)⟧');
    expect(groups[0]?.textContent).not.toContain('(row=6)');
    expect(screen.getByTestId('calc-results-more-reasons').textContent).toBe('⟦documents.calculationReasonsMore (count=1)⟧');
  });

  /** Mutation: keep the general hint — the page says "not recalculated yet" beside the rows of the last calculation. */
  it('the empty state does not deny the calculation whose rows are named above', async () => {
    show([rejected]);

    await screen.findByText('⟦documents.noCalculationResultsReasonsHint⟧');
    expect(screen.queryByText('⟦documents.noCalculationResultsHint⟧')).toBeNull();
  });

  /** One entry stands for a whole table, and its rows are left out on purpose: "1 row not calculated" was wrong twice. */
  it('inactive rows are named as the reason and are not counted as rows the calculation missed', async () => {
    show([issue(1, 1, { kind: 'RowInactive', rowKey: '', affectedCount: 12 })]);

    const group = await screen.findByTestId('calc-results-reason');
    expect(group.textContent).toContain('document.inactiveRows.group (table=Sheet · Unit 400, rows=');
    expect(group.textContent).toContain('(count=12)');
    expect(group.textContent).toContain('⟦document.inactiveRows.hint⟧');
    expect(screen.queryByTestId('calc-results-not-calculated-count')).toBeNull();
    await screen.findByText('⟦documents.noCalculationResultsReasonsHint⟧');
  });

  it('без проблем розрахунку нічого зайвого не з’являється', async () => {
    show([]);

    await waitFor(() => expect(screen.getByTestId('calc-results-count')).toBeTruthy());
    expect(screen.queryByTestId('calc-results-not-calculated-count')).toBeNull();
    expect(screen.queryByTestId('calc-results-not-calculated')).toBeNull();
    // With no reason known, the general hint stays.
    expect(await screen.findByText('⟦documents.noCalculationResultsHint⟧')).toBeTruthy();
  });
});
