import { useState, type ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { MappingPreview } from '@/api/types';
import { issue, table } from '@/features/calculationIssues/__tests__/fixtures';
import { DocumentOwnerFilter } from '@/features/documents/DocumentOwnerFilter';
import { UnmatchedRowsBanner } from '@/features/documents/UnmatchedRowsBanner';
import { JobListCeiling } from '@/features/jobs/api';
import { ProjectTasksSection } from '@/features/jobs/ProjectTasksSection';
import { MappingRows } from '@/features/mapping/MappingRows';
import { MethodologyPublicationsPanel } from '@/features/methodologies/MethodologyPublicationsPanel';
import { ColumnDefPicker } from '@/features/methodologies/ColumnDefPicker';
import { AreaSelect } from '@/features/permits/nae/AreaSelect';
import { CellSourceSection } from '@/features/piData/CellSourceSection';
import { FailedListLimit, RecalcFailedDocuments } from '@/features/recalc/RecalcFailedDocuments';
import { RegistryHistory } from '@/features/registries/RegistryConstructor';
import { RegistryExternalKeysPanel } from '@/features/registries/RegistryExternalKeysPanel';
import { MentionTasksSection } from '@/features/tableChat/MentionTasksSection';
import { testTheme } from '@/test/render';

/**
 * A list with a limit says on its screen that it is a part. `ListPartNote.test.tsx` shows how the line looks; here - that every
 * screen really puts it under its list: without it the hundredth item simply does not exist for the person.
 */
const Part = { shown: 1, total: 7 };
const More = { shown: 1, total: null };

/** Answers by a part of the address; an unknown one is an empty page. */
function serve(answers: Record<string, unknown>): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const key = Object.keys(answers).find((part) => url.includes(part));
      const body = key === undefined ? { items: [], nextCursor: null, totalCount: null } : answers[key];

      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function show(node: ReactNode): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>{node}</MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function note(): Promise<string> {
  await waitFor(() => expect(document.querySelector('[data-list-part], [data-truncated-list]')).not.toBeNull(), { timeout: 5000 });

  return document.querySelector('[data-list-part], [data-truncated-list]')?.textContent ?? '';
}

/** Opens a select and gives its last item. */
async function lastOption(name: string): Promise<HTMLElement> {
  const field = (await screen.findByRole('textbox', { name })) as HTMLInputElement;
  await waitFor(() => expect(field.disabled).toBe(false), { timeout: 5000 });
  fireEvent.click(field);
  await waitFor(() => expect(screen.getAllByRole('option').at(-1)?.textContent).toMatch(/common\.(shownSoFar|listPart)/), { timeout: 5000 });

  return screen.getAllByRole('option').at(-1)!;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('a screen with a cut list says so', () => {
  it('changes of a registry', async () => {
    serve({});
    const entry = { changedAt: '2026-05-01T10:00:00Z', entityType: 'cfg.RegistryDef', operation: 'SaveDefinition', oldJson: '{}', newJson: '{}', changeReason: 'x', changedByUserId: 9 };
    show(<RegistryHistory entries={[entry]} part={More} userNames={new Map()} usersResolved={false} />);

    expect(await note()).toContain('common.shownSoFar');
  });

  it('rows of a mapping preview', async () => {
    serve({});
    const preview: MappingPreview = {
      sourceEntityId: 1,
      code: 'S',
      displayName: 'S',
      fromUtc: '2026-09-01T00:00:00Z',
      toUtc: '2026-09-08T00:00:00Z',
      pointsSeen: 7,
      isTruncated: false,
      fields: [],
      rows: [],
      unmappedSourceFields: [],
      uncoveredColumns: [],
      rowsPart: Part,
    };
    show(<MappingRows preview={preview} />);

    expect(await note()).toContain('common.listPart (shown=1, total=7)');
  });

  it('sources of a cell', async () => {
    serve({
      '/cell-source': {
        periodKey: 202601,
        windowPeriodKey: 202601,
        windowMonth: null,
        periodFromUtc: '2026-01-01T00:00:00Z',
        periodToUtc: '2026-02-01T00:00:00Z',
        sources: [
          {
            mapId: 11,
            sourceEntityId: 3,
            sourceEntityCode: 'S',
            sourceEntityName: 'S',
            sourcePath: 'S|A',
            aggregation: 'Sum',
            sourceUnitCode: 'kg',
            targetUnitCode: 't',
            isActive: true,
            pointCount: 1,
            lastCollection: { lastRunId: null, lastRunStatus: null, lastRunStartedAt: null, lastRunFinishedAt: null, lastSucceededAt: null },
            events: [],
            fold: null,
          },
        ],
        eventSources: [],
        sourcesPart: More,
      },
    });
    show(<CellSourceSection cell={{ documentId: 7, tableInstanceId: 70, rowKey: 'R1', columnDefId: 5 }} />);

    expect(await note()).toContain('common.shownSoFar');
  });

  it('ended projects that were not checked, also when nothing was found among the others', async () => {
    serve({ '/me/project-tasks': { items: [], nextCursor: null, archivePart: { shown: 10, total: 14 } } });
    show(<ProjectTasksSection opened />);

    expect(await note()).toContain('myTasks.projectTasks.archivePart (shown=10, total=14)');
  });

  it('allowed values of a table without its rule', () => {
    serve({});
    const hint = { tableCode: 'T1', sheetCopyId: null, methodologies: [], columns: [{ code: 'C', nameL10n: { values: { en: 'C' } } }], options: [['A']], optionsPart: Part };
    show(
      <UnmatchedRowsBanner
        userId={7}
        rows={{ issues: [issue(1, 1)], hints: [hint], finishedAt: null, formulaErrors: [] }}
        tables={[table(1, 'Table')]}
        onOpenRow={vi.fn()}
      />,
    );

    expect(screen.getByTestId('document-unmatched-rows-allowed').textContent).toContain('common.listPart (shown=1, total=7)');
  });

  it('owners of documents: the line stays while a name is typed', async () => {
    serve({ '/documents/owners': { items: [{ userId: 7, displayName: 'Person A', documentCount: 2 }], part: More } });
    show(<DocumentOwnerFilter owner={null} mine={false} onChange={vi.fn()} projectId={null} periodKey={null} />);

    const last = await lastOption('⟦documents.owner⟧');
    expect(last.getAttribute('data-combobox-disabled')).not.toBeNull();

    fireEvent.change(screen.getByRole('textbox', { name: '⟦documents.owner⟧' }), { target: { value: 'nobody here' } });
    await waitFor(() => expect(screen.getAllByRole('option')).toHaveLength(1));
    expect(screen.getByRole('option').textContent).toContain('common.shownSoFar');
  });

  it('columns for a methodology', async () => {
    const column = { id: 6, code: 'C', headerL10n: { values: { en: 'C' } }, tableDefId: 1, tableCode: 'T', sheetDefId: 1, sheetCode: 'S', templateVersionId: 1 };
    serve({ '/column-defs/search': { items: [column], part: More } });
    show(<ColumnDefPicker label="Column" description="d" disabled={false} value={0} onChange={vi.fn()} />);

    expect((await lastOption('Column')).textContent).toContain('common.listPartNarrow');
  });

  it('areas of a permit', async () => {
    serve({
      '/registries/system-codes': [{ role: 'air.area', code: 'AREAS' }],
      '/registries/AREAS/': { items: [{ id: 1, code: 'A1', display: 'Area 1', values: {} }], nextCursor: '1', totalCount: null },
    });
    show(<AreaSelect label="Area" value="" onChange={vi.fn()} />);

    expect((await lastOption('Area')).textContent).toContain('common.shownSoFar');
  });

  it('draft projects of the next year', async () => {
    serve({ '/project-tasks': { items: [], nextCursor: null, activationPart: { shown: 20, total: 23 } } });
    show(<ProjectTasksSection opened />);

    expect(await note()).toContain('myTasks.projectTasks.activationPart (shown=20, total=23)');
  });

  it('mentions of a person', async () => {
    const mention = { messageId: 1, documentId: 1, tableCode: 'T', periodKey: 202601, authorUserId: 2, authorName: 'A', snippet: 's', createdAt: '2026-05-01T10:00:00Z' };
    serve({ '/table-discussion-mentions': { items: [mention], part: More } });
    show(<MentionTasksSection opened />);

    expect(await note()).toContain('common.shownSoFar');
    expect(document.querySelector('[data-section-count]')?.textContent).toBe('1+');
  });

  it('publications of a methodology', async () => {
    const entry = { id: 1, changedAt: '2026-05-01T10:00:00Z', methodologyVersionId: 1, version: '1.0', changeReason: null, changedByUserId: 1, changedByName: 'A', resultDiffJson: null };
    serve({ '/publications': { items: [entry], part: Part } });
    show(<MethodologyPublicationsPanel methodologyId={1} />);
    fireEvent.click(screen.getByTestId('methodology-section-toggle-publications'));

    expect(await note()).toContain('common.listPart (shown=1, total=7)');
  });

  it('an entry behind the first page of a registry is found by typing and stays chosen', async () => {
    const page = { items: [{ id: 1, code: 'A1', display: 'Area 1', values: {} }], nextCursor: '1', totalCount: null };
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(String(input), 'http://x');
        const body = url.pathname.endsWith('/system-codes')
          ? [{ role: 'air.area', code: 'AREAS' }]
          : url.searchParams.get('q') === 'far'
            ? { items: [{ id: 900, code: 'Z9', display: 'Far area', values: {} }], nextCursor: null, totalCount: null }
            : url.searchParams.get('q') === 'Far area (Z9)'
              ? { items: [], nextCursor: null, totalCount: null }
              : page;

        return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }),
    );
    function Form() {
      const [value, setValue] = useState('');

      return <AreaSelect label="Area" value={value} onChange={setValue} />;
    }
    show(<Form />);
    await lastOption('Area');

    const field = screen.getByRole('textbox', { name: 'Area' }) as HTMLInputElement;
    fireEvent.change(field, { target: { value: 'far' } });
    fireEvent.click(await screen.findByRole('option', { name: 'Far area (Z9)' }, { timeout: 5000 }));
    await waitFor(() => expect(field.value).toBe('Far area (Z9)'));
    await new Promise((done) => setTimeout(done, 500));
    expect(field.value).toBe('Far area (Z9)');

    // Opened again: the name in the field is no search, so the first page is offered and says that there is more.
    expect((await lastOption('Area')).textContent).toContain('common.shownSoFar');
  });

  // The server refuses a list longer than its limit, so the request of one more than is shown has to stay within it.
  it('documents whose recalculation failed', async () => {
    const failed = Array.from({ length: JobListCeiling + 10 }, (_, n) => ({ jobId: `j${String(n)}`, documentId: n + 1, state: 'Failed', errorCode: null }));
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const limit = Number(new URL(String(input), 'http://localhost').searchParams.get('limit'));
        const refused = limit > JobListCeiling;
        const body = refused ? { title: 'No', status: 422, errorCode: 'ECR-REQ-0422', correlationId: 'c' } : failed.slice(0, limit);

        return new Response(JSON.stringify(body), { status: refused ? 422 : 200, headers: { 'Content-Type': 'application/json' } });
      }),
    );
    show(<RecalcFailedDocuments parentJobId="p" />);

    await waitFor(() => expect(document.body.textContent).not.toContain('common.loading'), { timeout: 5000 });
    expect(document.body.textContent).not.toContain('recalcProgress.failedListError');
    expect(await note()).toContain(`common.shownSoFar (shown=${String(FailedListLimit)})`);
    expect(document.querySelectorAll('[data-recalc-failed-doc]')).toHaveLength(FailedListLimit);
  });

  it('links of a registry entry to its sources', async () => {
    const link = { id: 1, dataSourceId: 1, dataSourceCode: 'SRC', externalId: 'X', externalPath: null, missingInSourceSince: null };
    serve({ '/external-keys': { items: [link], nextCursor: '1', totalCount: null }, '/data-sources': [] });
    show(<RegistryExternalKeysPanel registryCode="R" entryId={1} />);

    expect(await note()).toContain('common.shownSoFar');
  });
});
