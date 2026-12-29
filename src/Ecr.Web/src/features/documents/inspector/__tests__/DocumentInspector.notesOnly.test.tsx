import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import type { DocumentCalcStatus } from '@/features/documents/calcStatus/calcStatusModel';
import { calcStatusKey } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { testTheme } from '@/test/render';
import { DocumentInspector } from '../DocumentInspector';

/**
 * D-616: the panel has only lines that no number counts. The button says so without a number, never "No issues" over a panel with something to read.
 *
 * Mutation: the button without `noted` - the first two are red.
 */
const Doc = 2;
const Period = 203104;
const Tables = [
  {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'S1',
    sheetDefId: 7,
    sheetNameL10n: { values: { en: 'Sheet' } },
    sheetOrdinal: 0,
    tableCode: 'T1',
    tableDefId: 5,
    tableInstanceId: 50,
    tableNameL10n: { values: { en: 'Table' } },
    tableOrdinal: 0,
  } as DocumentTableDto,
];
const Finding: ValidationFindingDto = {
  severity: 'Warning',
  ruleCode: 'HRS',
  message: 'Hours',
  tableDefId: 5,
  rowKey: 'R1',
  columnCode: 'C1',
  blocksSave: false,
};

function button(messages: ValidationFindingDto[], checked: boolean, changed = true): HTMLElement {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  client.setQueryData(calcStatusKey(Doc, Period), {
    periodKey: Period,
    resultsStale: false,
    staleMonths: changed ? [{ periodKey: Period, since: '2031-05-01T00:00:00Z', recalculable: false, lockedReason: 'approved' }] : [],
    activeJobs: [],
    calculatedAt: '2031-05-01T00:00:00Z',
  } as unknown as DocumentCalcStatus);
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[`/documents/${String(Doc)}`]}>
          <DocumentInspector
            documentId={Doc}
            periodKey={Period}
            tables={Tables}
            messages={checked ? messages : null}
            onSelectFinding={() => undefined}

          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
  return document.querySelector<HTMLElement>('[data-inspector-issues]')!;
}

describe('the Issues button over lines that are not counted', () => {
  beforeEach(() => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } })));
  });
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it.each([true, false])('says that there are notes, without a number (checked: %s)', (checked) => {
    const issues = button([], checked);

    expect(issues.textContent).toBe('⟦inspector.issues.notesOnly⟧');
    expect(issues.title).toContain('inspector.issues.notesOnlyTitle');
    expect(issues.title.includes('inspector.notValidatedTitle')).toBe(!checked);
    expect(issues.dataset['inspectorNotes']).toBe('true');
  });

  it('with a counted issue the button is as before', () => {
    const issues = button([Finding], true);

    expect(issues.textContent).toContain('inspector.issues.trigger');
    expect(issues.dataset['inspectorIssues']).toBe('1');
    expect(issues.dataset['inspectorNotes']).toBeUndefined();
  });

  it('without any line it still says "No issues"', () => {
    expect(button([], true, false).textContent).toBe('⟦inspector.noIssues⟧');
  });
});
