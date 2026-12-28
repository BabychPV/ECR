import type { JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { RestartConfirm } from '@/features/approvalRoutes/RestartConfirm';
import type { ApprovalRouteImpactDto } from '@/features/approvalRoutes/approvalRoutesApi';
import PurgeDocumentModal from '@/features/documents/PurgeDocumentModal';
import { ApprovalQueueSection } from '@/features/jobs/ApprovalQueueSection';
import { ReturnedSheetsSection } from '@/features/jobs/ReturnedSheetsSection';
import { ArchiveReadinessPanel } from '@/features/projects/ArchiveReadinessPanel';
import { DocumentAccessModeRow } from '@/features/projects/DocumentAccessModeRow';
import { SourceImpactModal } from '@/features/workflow/SourceImpactModal';
import type { SourceImpact } from '@/features/workflow/sourceImpact';
import { loadCatalog, setLanguage } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedSql } from '@/test/seedSql';

/**
 * A list with rows of many projects, a dialog or a panel of one project: 202601 is January in a project of months, the first quarter in a project of
 * quarters and the year in a project of years. Each place says it in the language of the person.
 */

const seed = readSeedSql();
const Kinds = ['Monthly', 'Quarterly', 'Yearly'] as const;
const Languages = ['en', 'ru', 'kz'] as const;
type Kind = (typeof Kinds)[number];
type Lang = (typeof Languages)[number];

const Keys = ['periods.month.1', 'periods.monthOf', 'periods.quarterOf'] as const;

function seedText(key: string, lang: Lang): string {
  const found = new RegExp(`\\(N'${key.replaceAll('.', '\\.')}',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'`).exec(seed);
  if (found === null) throw new Error(`${key}/${lang} is not in the seed`);
  return found[1]!.replaceAll("''", "'");
}

const strings = (lang: Lang): Record<string, string> => Object.fromEntries(Keys.map((key) => [key, seedText(key, lang)]));

/** The names 202601 has, by kind; Russian and Kazakh are read from the seed, English is written out. */
function nameOf(kind: Kind, lang: Lang): string {
  if (lang === 'en') return { Monthly: 'January 2026', Quarterly: 'Q1 2026', Yearly: '2026' }[kind];
  if (kind === 'Yearly') return '2026';
  const [template, values] =
    kind === 'Quarterly' ? [seedText('periods.quarterOf', lang), { quarter: '1' }] : [seedText('periods.monthOf', lang), { month: seedText('periods.month.1', lang) }];
  return Object.entries({ ...values, year: '2026' }).reduce((text, [name, value]) => text.replace(`{${name}}`, value), template);
}

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': status === 200 ? 'application/json' : 'application/problem+json' } });

const Key = 202601;
const Sheet = { sheetDefId: 3, sheetCode: 'S1', periodKey: Key, documentId: 11, documentKey: 'DOC-1', projectCode: 'P7' };

function answer(url: string, method: string, kind: Kind): Response {
  const lang = /\/ui-strings\/([a-z]+)/.exec(url)?.[1] as Lang | undefined;
  if (lang !== undefined) return json({ languageCode: lang, revision: 1, strings: strings(lang) });
  if (url.includes('approval-queue')) {
    const item = { ...Sheet, templateCode: 'T', submittedAt: '2026-02-01T09:30:00Z', submittedByDisplayName: 'A', stepOrdinal: 1, stepCount: 2, stepRoleCode: 'R' };
    return json({ items: [item], nextCursor: null });
  }
  if (url.includes('returned-sheets')) {
    const item = { ...Sheet, documentNameL10n: null, sheetNameL10n: null, returnedAt: '2026-02-01T09:30:00Z', returnedByDisplayName: 'A', reason: 'r' };
    return json({ items: [item], nextCursor: null });
  }
  if (url.includes('/deletion-preview')) {
    return json({
      documentId: 11, projectId: 7, projectCode: 'P7', code: 'DOC-1', templateCode: 'T',
      counts: { cells: 1, calculationResults: 0, calculationRuns: 0, calculationIssues: 0, approvalEvents: 0, approvalStates: 0, submissionSnapshots: 0, chatMessages: 0 },
      dataMonths: [Key], archivedPeriodKeys: [], dependants: [], eventMaps: [], approvedMonths: [], blocker: null,
    });
  }
  if (url.includes('/archive-readiness')) {
    const pending = { documentId: 11, documentName: 'DOC-1', documentSheetId: 700, sheetCode: 'S1', sheetName: {}, copyOrdinal: 1, periodKey: Key, status: 'Submitted' };
    return json({
      projectId: 7, projectStatus: 'Active', ready: false, manualBlockers: [], blockers: ['Returned'], autoMarkEnabled: false,
      windowEndsAtUtc: '2027-02-14T19:00:00Z', windowClosed: false, openPeriodKeys: [], documentReopenPeriodKeys: [], returnedTotal: 0, returned: [],
      returnedDocuments: [], submittedNotApprovedTotal: 1, submittedNotApproved: [pending], waivedSheets: 0, recalculationsActive: 0, streamSyncsActive: 0,
      waivers: [], canWaive: false, returnedNotNamed: 0, submittedNotNamed: 0,
    });
  }
  if (method === 'PUT') {
    const item = { kind: 'SubmittedSheet', documentId: 11, documentKey: 'DOC-1', sheetCode: 'S1', tableCode: null, periodKey: Key, monthNumber: null };
    return json(
      { title: 'Busy', status: 409, errorCode: 'ECR-PRJ-4091', correlationId: 'c', detail: 'busy', messageKey: 'err.ECR-PRJ-4091.accessModeBusy', items: [item] },
      409,
    );
  }
  if (url.includes('/api/v1/projects')) return json({ items: [{ id: 7, code: 'P7', status: 'Active', periodKind: kind }], nextCursor: null, totalCount: 1 });

  return json(null);
}

const nothing = (): void => undefined;

const impact = {
  action: 'reopen', policy: 'Warn', required: true, blocked: false, reasonRequired: false, impactHash: 'h', sourceMonths: [202603], dependentCount: 1,
  approvedCount: 0, canRecalculateApproved: false, wholeYearReason: null,
  consumers: [
    {
      bindingCode: 'B', templateCode: 'T', documentId: 11, projectCode: 'P7', documentKey: 'DOC-1', periodKey: Key, approved: false, willRecalculate: true,
      skipReason: null, sheets: [], reason: 'sourceMonth', readsPeriodKey: null,
    },
  ],
} as unknown as SourceImpact;

const restart = {
  total: 1, visible: 1, truncated: false,
  sheets: [{ ...Sheet, projectId: 7, documentCode: 'DOC-1', sheetCopyId: null, projectName: null, documentName: null, sheetName: null, sheetDisplayName: null }],
} as unknown as ApprovalRouteImpactDto;

const Places: Record<string, (kind: Kind) => JSX.Element> = {
  'the queue of approvals': () => <ApprovalQueueSection opened />,
  'the returned sheets': () => <ReturnedSheetsSection opened />,
  'the documents that read a source': () => <SourceImpactModal opened action="reopen" impact={impact} onConfirm={nothing} onClose={nothing} />,
  'the sheets whose approval starts again': () => <RestartConfirm impact={restart} isPending={false} onConfirm={nothing} onClose={nothing} />,
  'the deletion of a document': () => <PurgeDocumentModal documentId={11} code="DOC-1" opened onClose={nothing} />,
  'the readiness for the archive': (kind) => <ArchiveReadinessPanel projectId={7} periodKind={kind} />,
  'what keeps the access mode': (kind) => <DocumentAccessModeRow projectId={7} periodKind={kind} mode="Legacy" canChange />,
};

function show(place: string, kind: Kind): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>{Places[place]!(kind)}</MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

let kindNow: Kind = 'Monthly';

beforeEach(() => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => answer(String(input), init?.method ?? 'GET', kindNow)));
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  setLanguage('en');
});

async function speak(lang: Lang): Promise<void> {
  setLanguage(lang);
  await loadCatalog(lang, 'private');
}

/** The right name is on the page, and no name of another kind. */
async function expectName(kind: Kind, lang: Lang): Promise<void> {
  const others = Kinds.filter((other) => other !== kind && other !== 'Yearly').map((other) => nameOf(other, lang));
  await waitFor(() => {
    const text = document.body.textContent ?? '';
    expect(text).toContain(nameOf(kind, lang));
    for (const other of others) expect(text).not.toContain(other);
    expect(text).not.toContain(String(Key));
  });
}

describe('a period is named by the kind of its project', () => {
  it.each(Object.keys(Places).flatMap((place) => Kinds.map((kind) => [place, kind] as const)))('%s: %s', async (place, kind) => {
    kindNow = kind;
    await speak('en');
    show(place, kind);
    if (place === 'what keeps the access mode') {
      fireEvent.click(screen.getByRole('button', { name: /accessMode\.turnOn/ }));
      const dialog = await screen.findByRole('dialog');
      fireEvent.click([...dialog.querySelectorAll('button')].find((button) => /accessMode\.turnOn/.test(button.textContent ?? ''))!);
    }

    await expectName(kind, 'en');
  });

  it.each(Languages.flatMap((lang) => Kinds.map((kind) => [lang, kind] as const)))('in the language %s: %s', async (lang, kind) => {
    kindNow = kind;
    await speak(lang);
    show('the queue of approvals', kind);

    await expectName(kind, lang);
  });
});
