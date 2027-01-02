import { existsSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import type { CalculationIssue, FormulaErrorIssue, SourceIssue } from '@/features/calculationIssues/api';
import { lockedMonthKey } from '@/features/calculationIssues/lockedMonths';
import { compositionIssues, type CompositionIssue } from '../../compositions/compositionIssues';
import { registryNoteIssues } from '../registryNoteIssues';
import { buildDocumentIssues, issueSummary, type IssueItem, type IssueSources } from '../documentIssuesModel';

/**
 * The Issues panel and the list of documents give the same number for every kind of issue. Both read `issue-kinds.json`: the panel here, the
 * list in `DocumentListYearIssuesTests.Parity.cs`, which is also red when the server has a kind that is not in the file.
 *
 * Mutation: `InputsByMonth` is again shown in a submitted sheet, or beside the empty cell of its row - red.
 */
const Root = resolve(__dirname, '../../../../../../..');
const Situations = ['open', 'submitted', 'emptyCell', 'formulaError'] as const;
type Situation = (typeof Situations)[number];
type Kind = {
  readonly kind: string;
  readonly from: 'row' | 'formula' | 'source' | 'composition' | 'note';
  /** Where the number of the list is proven, or why the list does not count it; not set - `DocumentListYearIssuesTests.Parity.cs`. */
  readonly list?: { readonly test?: string; readonly notCounted?: string };
} & Partial<Readonly<Record<Situation, readonly [number, number]>>>;
const { kinds } = JSON.parse(readFileSync(resolve(Root, 'tests/Ecr.TestKit/Fixtures/issue-kinds.json'), 'utf-8')) as { kinds: Kind[] };

/**
 * What else the panel is made of. A new part does not compile here until it is said how the list counts it.
 */
const NotCounted = 'shown and counted by neither (D-616)';
const Parts: Readonly<Record<keyof IssueSources, string>> = {
  tables: 'names',
  periodKey: 'names',
  yearLayout: 'names',
  names: 'names',
  periodName: 'names',
  messages: 'the saved check: CheckIssueCounts',
  calc: 'the kinds of the file',
  compositions: 'the kinds of the file',
  waiting: 'ext.WaitingCellValue',
  lockedMonths: 'submitted',
  submittedTables: 'submitted',
  needsInput: 'cells typed and not checked yet',
  attention: 'cells typed and not checked yet',
  edited: 'cells typed and not checked yet',
  calcSaved: 'cells typed and not calculated yet',
  calcState: 'cells typed and not calculated yet',
  retired: NotCounted,
  approvedMonths: NotCounted,
  registryNotes: NotCounted,
};

const Month = 203104;
const Table = {
  allowsDynamicRows: false,
  copyOrdinal: 1,
  isCopyable: false,
  maxDynamicRows: null,
  sheetCode: 'S1',
  sheetCopyId: null,
  sheetDefId: 7,
  sheetNameL10n: { values: { en: 'Sheet' } },
  sheetOrdinal: 0,
  tableCode: 'T1',
  tableDefId: 5,
  tableInstanceId: 50,
  tableNameL10n: { values: { en: 'Table' } },
  tableOrdinal: 0,
} as DocumentTableDto;

const Composition = { periodKey: Month, caseEntryId: 11, caseName: null, streamName: null, validFrom: null, sum: '95', count: 1 } as unknown as CompositionIssue;

const Nothing: IssueSources = {
  tables: [Table],
  periodKey: Month,
  yearLayout: false,
  messages: [],
  calc: [],
  needsInput: [],
  attention: [],
  edited: new Set(),
  names: { rowName: (_table, row) => row, columnName: (_table, column) => column },
};

const formula = (kind: string, columnCode: string): FormulaErrorIssue =>
  ({
    tableCode: 'T1',
    sheetCopyId: null,
    rowKey: 'R1',
    rowNumber: 1,
    columnCode,
    columnHeaderL10n: null,
    kind: kind === 'Error' ? 'Error' : 'Blocked',
    errorCode: kind.startsWith('#') ? kind : '#DIV/0',
    formula: null,
    inputs: null,
    source: null,
    since: '2031-04-02T08:00:00Z',
    rowLabelL10n: null,
    dependentCount: 0,
    sourceTemplateCode: null,
  }) as unknown as FormulaErrorIssue;

function panel(kind: Kind, situation: Situation): readonly [number, number] {
  const issue = {
    tableCode: 'T1',
    sheetCopyId: null,
    rowNumber: 1,
    rowKey: 'R1',
    kind: kind.kind,
    methodologyCode: 'M1',
    detectedAt: '',
    columns: [{ code: 'Z1', nameL10n: { values: { en: 'Z' } } }],
  } as unknown as CalculationIssue;
  const source = {
    kind: kind.kind,
    periodKey: Month,
    sourcePeriodKey: Month,
    sourceDocumentId: 42,
    sourceDocumentKey: 'SRC',
    sourceTemplateCode: 'SRC',
    projectCode: 'P',
    cells: [],
  } as unknown as SourceIssue;
  const empty = {
    severity: 'Error',
    ruleCode: 'ECR-CELL-0422',
    message: 'empty',
    tableDefId: 5,
    rowKey: 'R1',
    columnCode: 'C1',
    blocksSave: false,
  } as unknown as ValidationFindingDto;
  const { document } = issueSummary(
    buildDocumentIssues({
      ...Nothing,
      messages: situation === 'emptyCell' ? [empty] : [],
      calc: [
        {
          periodKey: Month,
          rows: {
            issues: kind.from === 'row' ? [issue] : [],
            hints: [],
            formulaErrors: [
              ...(kind.from === 'formula' ? [formula(kind.kind, 'C2')] : []),
              ...(situation === 'formulaError' ? [formula('Error', 'C1')] : []),
            ],
            finishedAt: null,
            sourceIssues: kind.from === 'source' ? [source] : [],
          },
        },
      ],
      // The server answers a note beside the issues, not among them.
      registryNotes:
        kind.from === 'note' ? registryNoteIssues([{ periodKey: Month, note: 'Ended', tableCode: 'T1', sheetCopyId: null, rows: 1 }], [Table], false) : [],
      compositions: kind.from === 'composition' ? compositionIssues([Composition], false) : [],
      ...(situation === 'submitted' ? { lockedMonths: new Set([lockedMonthKey(5, Month)]), submittedTables: new Set([5]) } : {}),
    }),
    'S1',
  );

  return [document.errors, document.warnings];
}

describe('one number for the panel and the list of documents', () => {
  it.each(kinds.flatMap((kind) => Situations.filter((situation) => kind[situation] !== undefined).map((situation) => [kind.kind, situation, kind] as const)))(
    '%s, %s',
    (_name, situation, kind) => {
      expect(panel(kind, situation)).toEqual(kind[situation]);
    },
  );

  // Mutation: a kind in the file with its name only - red.
  it('every kind has a number to compare', () => {
    expect(kinds.filter((kind) => Situations.every((situation) => kind[situation] === undefined)).map((kind) => kind.kind)).toEqual([]);
  });

  it('the file names a test of the list that knows the kind, or says why the list does not count it', () => {
    expect(kinds.length).toBeGreaterThan(20);
    for (const { kind, list } of kinds.filter((candidate) => candidate.list !== undefined)) {
      if (list?.test === undefined) {
        expect(list?.notCounted, kind).toBeTruthy();
        continue;
      }
      const test = resolve(Root, list.test);
      expect(existsSync(test) && readFileSync(test, 'utf-8').includes(kind), kind).toBe(true);
    }
  });

  // Mutation: either part among the counted lines again - red.
  it('the parts that the list does not count are shown and not counted', () => {
    const parts = Object.entries(Parts).filter(([, how]) => how === NotCounted).map(([part]) => part);
    expect(parts).toEqual(['retired', 'approvedMonths', 'registryNotes']);
    for (const part of parts) {
      const line: IssueItem = { ...compositionIssues([Composition], false)[0]!, id: `one of ${part}`, count: 3 };
      const issues = buildDocumentIssues({ ...Nothing, [part]: [line] });

      expect(issues.noted?.map((item) => item.id), part).toEqual([line.id]);
      expect(issueSummary(issues, 'S1').document, part).toEqual({ errors: 0, warnings: 0 });
    }
  });
});
