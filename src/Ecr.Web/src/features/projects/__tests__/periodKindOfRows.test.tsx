import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { MethodologyPublicationDiff } from '@/api/types';
import { CellChangesTable, type CellChange } from '@/features/audit/CellChangesTable';
import { WorkflowEventsPanel } from '@/features/audit/WorkflowEventsPanel';
import { consistencyFindingText } from '@/features/consistency/consistencyFindingText';
import { periodNameOf } from '@/features/documents/documentPeriod';
import { PublishVersionDialogs } from '@/features/methodologies/PublishVersionDialogs';
import { MentionTasksSection } from '@/features/tableChat/MentionTasksSection';
import { testTheme } from '@/test/render';

/** J17: a row of a list of many projects says the kind of its period, and the second quarter is not called "February 2026". */

const Key = 202602;
const nothing = (): void => undefined;

const mention = (periodKind?: string): object => ({
  messageId: 31, documentId: 42, tableCode: 'T3', periodKey: Key, periodKind, authorUserId: 3, authorName: 'A', snippet: 'x', createdAt: '2026-06-01T10:00:00Z',
});

const event = (periodKind?: string): object => ({
  changedAt: '2026-07-05T10:00:00Z', action: 'Submit', fromStatus: 'Draft', toStatus: 'Submitted', comment: null, changedByUserId: 4,
  changedByDisplayName: 'A', documentId: 7, documentBusinessKey: 'DOC-7', sheetDefId: 2, sheetCode: 'S2', periodKey: Key, periodKind, stepOrdinal: null,
});

const change = (periodKind?: string): CellChange =>
  ({
    changedAt: '2026-07-05T10:00:00Z', periodKey: Key, periodKind, documentId: 7, rowKey: 'R1', columnDefId: 1, columnCode: 'C1', oldValue: '1',
    newValue: '2', changedByUserId: 5, origin: 'UserEdit', isLateEdit: false, rowAddedByUser: false, isOutOfWindow: false, isOverwrite: false, fromArchive: false,
  }) as CellChange;

const published = (periodKind?: string): MethodologyPublicationDiff =>
  ({
    methodologyVersionId: 50, previousVersionId: null, numeric: { before: 'Strict', after: 'Strict', isChanged: false },
    calendar: { before: 'Actual', after: 'Actual', isChanged: false }, changes: [], warnings: [],
    switchedOffBindings: [
      { outputCode: 'O', tableCode: 'T', columnCode: 'C', monthCount: 1, examples: '', months: [{ documentId: 100, periodKey: Key, periodKind }] },
    ],
  }) as unknown as MethodologyPublicationDiff;

const Places: Record<string, (kind?: string) => JSX.Element> = {
  'a mention in My tasks': () => <MentionTasksSection opened />,
  'a change of a cell in the audit': (kind) => <CellChangesTable items={[change(kind)]} />,
  'an approval event in the audit': () => <WorkflowEventsPanel from="2026-07-01" to="2026-07-31" />,
  'an approved month behind a binding switched off': (kind) => (
    <PublishVersionDialogs
      methodologyId={5} publishing={null} publishReason="" publishEffectiveFrom="" publishDiff={published(kind)} publishLoading={false} isPending={false}
      onReason={nothing} onEffectiveFrom={nothing} onClosePublishing={nothing} onCloseDiff={nothing} onPublish={nothing}
    />
  ),
};

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('a row of a list names its period by its kind', () => {
  it.each(Object.keys(Places).flatMap((place) => [[place, 'Quarterly'], [place, 'Monthly'], [place, undefined]] as const))('%s: %s', async (place, kind) => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        if (new URL(String(input), 'http://x').pathname === '/api/v1/me') return new Response(JSON.stringify({ permissions: [], denies: [], grants: {} }), { status: 200, headers: { 'Content-Type': 'application/json' } });
        const items = String(input).includes('table-discussion-mentions') ? [mention(kind)] : String(input).includes('/audit/workflow') ? [event(kind)] : [];
        return new Response(JSON.stringify({ items, nextCursor: null }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }),
    );
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter>{Places[place]!(kind)}</MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    const [quarter, month] = [periodNameOf(Key, 'Quarterly'), periodNameOf(Key)];
    const [name, other] = kind === 'Quarterly' ? [quarter, month] : [month, quarter];
    await waitFor(() => expect(document.body.textContent).toContain(name));
    expect(document.body.textContent).not.toContain(other);
  });

  it('a finding about an approved period names both periods, each by its own kind', () => {
    const text = (kinds: object): string =>
      consistencyFindingText(
        JSON.stringify({
          k: 'consistency.finding.STALE_APPROVED_DEPENDENT',
          p: { documentId: '96', periodKey: '202602', sourceDocumentId: '412', sourcePeriodKey: '202601', reason: 'notApproved', ...kinds },
        }),
      ).text;

    expect(text({ periodKind: 'Monthly', sourcePeriodKind: 'Quarterly' })).toContain(
      `periodKey=${periodNameOf(202602)}, sourceDocumentId=412, sourcePeriodKey=${periodNameOf(202601, 'Quarterly')}`,
    );
    expect(text({}), 'a finding written before: the kind is not known').toContain('periodKey=202602, sourceDocumentId=412, sourcePeriodKey=202601');
  });
});
