import { expect, type Locator, type Page } from '@playwright/test';
import { serveWorld, WorldDocument, WorldTable, type Language, type World } from './gridWorld';

/** The whole page of a document with made-up data, the server answered in the browser (`gridWorld.ts`): for the head, the tabs and the toolbar. */
export interface DocumentWorld extends World {
  readonly sheet: Readonly<Record<Language, string>>;
  readonly table: Readonly<Record<Language, string>>;
  /** A document of a year with months in columns; otherwise one of a month. */
  readonly year: boolean;
  /** Answers of this document alone, asked first; `undefined` - the usual one. */
  readonly answers?: (at: string) => unknown;
  readonly header?: readonly { readonly code: string; readonly label: string; readonly dataType: string; readonly value: unknown; readonly lookupRegistryDefId?: number }[];
  readonly stale?: boolean;
  /** Every month is submitted by this person and waits for a decision of the one who looks. */
  readonly submittedBy?: string;
  /** The person may write in the discussion of a table: its button stands in the head. */
  readonly discussion?: boolean;
  /** The marks of the closed months, as the card of the document gives them. */
  readonly closedMarks?: readonly { readonly periodKey: number; readonly kind: string; readonly causePeriodKey: number | null }[];
}

const Year = 2026;
export const FirstMonth = Year * 100 + 1;
const months = Array.from({ length: 12 }, (_, i) => Year * 100 + i + 1);
const day = (key: number, last = false): string => new Date(Date.UTC(Math.floor(key / 100), (key % 100) - (last ? 0 : 1), last ? 0 : 1)).toISOString();

export async function openDocument(page: Page, world: DocumentWorld, language: Language): Promise<Locator> {
  const user = { userId: 1, userName: 'stand', displayName: 'Stand User', language, denies: [], grants: { 'Project:1': 'Manage' }, mustChangePassword: false, isSimulation: false, simulatedForUserId: null };
  const permissions = ['Document.View', 'Document.Edit', 'Document.Submit', 'Document.Approve', 'Document.Export', 'Document.Import', 'Document.Validate', 'Calculation.Recalculate', 'Calculation.View', 'Registry.View', 'Project.View'];
  const status = (key: number): string => ((world.submittedBy !== undefined && (world.year || key === FirstMonth)) || (world.year && key === FirstMonth) ? 'Submitted' : 'Draft');
  const answer = (at: string): unknown => {
    const special = world.answers?.(at);
    if (special !== undefined) return special;
    if (at === '/me') return { ...user, permissions };
    if (at === '/projects/1/periods') {
      return {
        projectId: 1, periodKind: 'Monthly', currentPeriodMode: 'Auto', timeZoneId: 'UTC', policy: {},
        periods: months.map((key) => ({ id: key, periodKey: key, state: 'Open', isCurrent: key === FirstMonth, year: Year, sequence: key % 100, startsAt: day(key), endsAt: day(key, true), periodEnd: day(key, true).slice(0, 10), graceEndsAt: null, reopenedUntil: null })),
      };
    }
    if (at === '/projects') return { items: [{ id: 1, code: 'PRJ', nameL10n: { values: { en: 'Project' } }, status: 'Active' }], nextCursor: null, totalCount: 1 };
    const own = new RegExp(`^/documents/${String(WorldDocument)}(/.*)?$`).exec(at)?.[1];
    if (own === undefined && at !== `/documents/${String(WorldDocument)}`) return undefined;
    if (own === undefined) {
      return {
        businessKey: 'DOC-0001', createdAt: day(FirstMonth), id: WorldDocument, nameL10n: { values: { en: 'Yearly report of the site' } }, projectId: 1, sheetCount: 1,
        sheetStates: { S1: world.year ? 'Submitted' : status(FirstMonth) }, hasLateEdits: false, templateLayout: world.year ? 'YearWithMonthColumns' : null, resultsStale: world.stale ?? false, resultsStaleSince: null,
        ...(world.closedMarks === undefined ? {} : {
          sheets: [{ code: 'S1', nameL10n: { values: world.sheet }, state: world.year ? 'Submitted' : status(FirstMonth), recalculatedAfterSubmission: false, recalculatedAfterInputClosed: false, inputClosedMarks: world.closedMarks }],
        }),
      };
    }
    if (own === '/opening') {
      const document = `/documents/${String(WorldDocument)}`;
      return { periodKey: FirstMonth, calendar: answer('/projects/1/periods'), document: answer(document), tables: answer(`${document}/tables`) };
    }
    if (own === '/header') {
      return { documentId: WorldDocument, version: '1', recalculationJobs: null, fields: (world.header ?? []).map((field, i) => ({ headerFieldDefId: i + 1, isRequired: false, lookupRegistryDefId: null, ...field, label: { values: { en: field.label } } })) };
    }
    if (own === '/tables/status') return [];
    if (own === '/tables') {
      return [{ allowsDynamicRows: false, maxDynamicRows: null, sheetCode: 'S1', sheetDefId: 1, sheetNameL10n: { values: world.sheet }, sheetOrdinal: 0, tableCode: 'T1', tableDefId: 1, tableInstanceId: WorldTable, tableNameL10n: { values: world.table }, tableOrdinal: 0 }];
    }
    if (own === '/validation' || own === '/validate') return { documentId: WorldDocument, periodKey: FirstMonth, messages: [], validated: true };
    if (own === '/workflow/history') {
      return world.submittedBy === undefined ? [] : months.map((key) => ({ id: key, sheetCode: 'S1', sheetDefId: 1, sheetCopyId: null, periodKey: key, fromState: 'Draft', toState: 'Submitted', approvedBySubmitter: false, action: 'Submit', at: day(key, true), byDisplayName: world.submittedBy, byUserName: 'person', reason: null, stepOrdinal: null }));
    }
    if (own === '/version-moves') return { moves: [], olderOmitted: false };
    if (own === '/recall') return { canRecall: true };
    if (/^\/tables\/[^/]+\/messages$/.test(own) && world.discussion === true) {
      return { canModerate: false, canWrite: true, hasMoreBefore: false, lastMessageId: 0, lastReadMessageId: 0, messages: [], revision: 0 };
    }
    // The Info tab of the inspector: nothing is known of the chosen cell and its row.
    if (/^\/tables\/[^/]+\/cell-source$/.test(own)) return { binding: null, emptyWindow: null, eventSources: [], periodFromUtc: null, periodKey: FirstMonth, periodToUtc: null, sources: [] };
    if (own === '/calculation-row-status') return { countedBy: [], notCountedBy: [], status: null, statusLabel: '' };
    // The months of a document of a year say it themselves (`monthColumns`).
    if (own === '/approver-edit') return { canApproverEdit: !world.year && world.submittedBy !== undefined };
    if (own === '/discussions/summary' && world.discussion === true) return { canWrite: true, items: [] };
    if (own === '/period-reopen') return { active: null, canOpen: false, defaultOpenUntil: day(FirstMonth, true), denial: null, periodKey: FirstMonth };
    if (own === '/submission-target') {
      return {
        targetPeriodKey: !world.year || world.submittedBy === undefined ? FirstMonth + 1 : null, nextPeriodKey: null, periods: months.map((key) => ({ periodKey: key, state: 'Open', sheetStatus: status(key), submittable: status(key) === 'Draft' })),
        anchorUnapprovedSourcePeriodKey: null,
        monthColumns: world.columns.flatMap((column) => {
          const key = months[Number(column.monthNumber ?? 0) - 1];
          return key === undefined ? [] : [{ tableDefId: 1, columnCode: column.code, monthNumber: column.monthNumber, periodKey: key, sheetStatus: status(key), canDecide: status(key) === 'Submitted', canRecall: false, canReturn: false, unapprovedSourcePeriodKey: null }];
        }),
      };
    }

    return undefined;
  };
  await serveWorld(page, world, language, answer);
  await page.goto(`/documents/${String(WorldDocument)}`);
  const grid = page.locator('revo-grid').first();
  await expect(grid.locator('revogr-data[type="rgRow"] .rgCell').first()).toBeVisible({ timeout: 100_000 });

  return grid;
}
