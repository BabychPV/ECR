import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { testTheme } from '@/test/render';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { buildDocumentIssues, issueTotals, type DocumentIssues, type IssueNames } from '../documentIssuesModel';
import { IssuesPanel } from '../IssuesPanel';
import type { IssueRecalcAction } from '../issueRecalcAction';

/**
 * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-2): кожен показаний пункт Issues має ≥ 1 дію. Пункт «результати застаріли»
 * ІНШОГО аркуша в «Whole document» (дія «Перерахувати» — активного аркуша, комірки немає) раніше не мав жодної.
 */
const sheetA = {
  allowsDynamicRows: false,
  copyOrdinal: 1,
  isCopyable: false,
  maxDynamicRows: null,
  sheetCode: 'A',
  sheetCopyId: null,
  sheetDefId: 1,
  sheetNameL10n: { values: { en: 'Sheet A' } },
  sheetOrdinal: 0,
  tableCode: 'T1',
  tableDefId: 1,
  tableInstanceId: 10,
  tableNameL10n: { values: { en: 'Table 1' } },
  tableOrdinal: 0,
} as DocumentTableDto;
const sheetB = { ...sheetA, sheetCode: 'B', sheetDefId: 2, sheetNameL10n: { values: { en: 'Sheet B' } }, sheetOrdinal: 1, tableCode: 'T2', tableDefId: 2, tableInstanceId: 20 } as DocumentTableDto;

const names: IssueNames = { rowName: (_i, rowKey) => `row ${rowKey}`, columnName: (_i, code) => `Col ${code}` };

const finding = (partial: Partial<ValidationFindingDto>): ValidationFindingDto => ({
  severity: 'Error',
  ruleCode: 'CAP',
  message: 'Fuel is over the cap',
  tableDefId: 1,
  rowKey: 'R1',
  columnCode: 'C1',
  blocksSave: false,
  ...partial,
});

const Stale = finding({ ruleCode: 'ECR-SUB-4221', message: 'methodology results are stale', rowKey: null, columnCode: null });

function build(messages: ValidationFindingDto[]): DocumentIssues {
  return buildDocumentIssues({ tables: [sheetA, sheetB], periodKey: 202606, yearLayout: false, messages, calc: [], needsInput: [], attention: [], edited: new Set(), names });
}

const recalc = (): IssueRecalcAction => ({ loading: false, running: false, blockedReason: null, run: vi.fn() });

function show(issues: DocumentIssues, activeSheet: string, onGoSheet?: (key: string) => void): void {
  render(
    <MantineProvider theme={testTheme}>
      <IssuesPanel
        issues={issues}
        totals={issueTotals(issues, activeSheet)}
        activeSheet={activeSheet}
        activeSheetName={`Sheet ${activeSheet}`}
        onGo={() => undefined}
        onGoSheet={onGoSheet}
        onSplit={() => undefined}
        recalc={recalc()}
        checkedPeriod="June 2026"
        checkedAt={null}
      />
    </MantineProvider>,
  );
}

afterEach(cleanup);

describe('IssuesPanel: «Go to sheet» для пункту іншого аркуша без власної дії (AC-2)', () => {
  it('stale аркуша A, активний B, «Whole document»: є «Go to sheet», натиск відкриває аркуш A', () => {
    const onGoSheet = vi.fn();
    show(build([Stale]), 'B', onGoSheet);

    expect(document.querySelector('[data-issue-go]')).toBeNull();
    expect(document.querySelector('[data-issue-recalculate]')).toBeNull();
    const button = document.querySelector('[data-issue-go-sheet]') as HTMLButtonElement;
    expect(button.textContent).toBe('⟦inspector.issues.goToSheet⟧');
    fireEvent.click(button);
    expect(onGoSheet).toHaveBeenCalledExactlyOnceWith('A');
  });

  it('stale на АКТИВНОМУ аркуші — «Recalculate» як було, «Go to sheet» не з’являється', () => {
    show(build([Stale]), 'A', vi.fn());

    expect(document.querySelector('[data-issue-recalculate]')).not.toBeNull();
    expect(document.querySelector('[data-issue-go-sheet]')).toBeNull();
  });

  it('пункт з коміркою іншого аркуша — «Go to» (веде в комірку), «Go to sheet» зайве', () => {
    show(build([finding({ tableDefId: 1 })]), 'B', vi.fn());

    expect(document.querySelector('[data-issue-go]')).not.toBeNull();
    expect(document.querySelector('[data-issue-go-sheet]')).toBeNull();
  });

  it('усі пункти переліку документа мають ≥ 1 дію', () => {
    show(build([Stale, finding({ tableDefId: 1 }), finding({ tableDefId: 2, ruleCode: 'ECR-SUB-4221', rowKey: null, columnCode: null, message: 'stale B' })]), 'C', vi.fn());

    const rows = [...document.querySelectorAll('[data-issue-id]')];
    expect(rows.length).toBeGreaterThanOrEqual(3);
    for (const row of rows) {
      expect(row.querySelector('[data-issue-go],[data-issue-go-sheet],[data-issue-recalculate]'), row.getAttribute('data-issue-id') ?? '').not.toBeNull();
    }
  });
});
