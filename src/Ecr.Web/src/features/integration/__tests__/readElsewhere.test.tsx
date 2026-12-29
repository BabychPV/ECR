import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { SourceEntityStatus } from '@/api/types';
import { CollectionRunsPanel } from '@/features/integration/CollectionRunsPanel';
import { LastReadText } from '@/features/integration/sourcesPage/ReadCells';
import { inState, isDraft, needsAttention } from '@/features/integration/sourcesPage/model';
import type { ReadScope } from '@/features/integration/sourcesPage/scope';
import { formatDateTime } from '@/shared/format';
import { testTheme } from '@/test/render';

/**
 * F359: events, registries and calculation streams are read by their own synchronisation, which writes nothing into the log of collection
 * runs. The page took the log for the whole truth: "Nothing has been read" and "Draft, not read yet" stood beside a full list of events.
 */
configure({ asyncUtilTimeout: 10_000 });

const ReadAt = '2026-12-28T06:00:00Z';
const entity = (over: Record<string, unknown> = {}): SourceEntityStatus =>
  ({
    id: 21, code: 'Event_Template', displayName: 'Events', entityPath: null, dataSourceId: 1, dataSourceCode: 'PI_A', gapOverDays: null,
    isActive: true, kind: 'EventTemplate', lastRun: null, oldestGap: null, registryDefId: null, target: null, transport: 'PiSqlClient', ...over,
  }) as unknown as SourceEntityStatus;
const Synced = entity({ readElsewhereAt: ReadAt });
/** F369: its synchronisation keeps one time only, that of the last try, and this try failed. */
const Refused = entity({ readElsewhereAt: ReadAt, readElsewhereFailed: true });

const wrap = (node: React.ReactNode): void => {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>{node}</MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
};

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('an item read past the log of runs', () => {
  it('is neither "never read" nor a draft nor a problem; one nobody read still is', () => {
    expect([inState(Synced, 'never'), needsAttention(Synced), isDraft(Synced, undefined)]).toEqual([false, false, false]);
    expect([inState(entity(), 'never'), needsAttention(entity()), isDraft(entity(), undefined)]).toEqual([true, true, true]);
  });

  it('names the moment of that read, also when it is inactive', () => {
    wrap(<LastReadText entity={Synced} />);
    expect(document.body.textContent).toContain(formatDateTime(ReadAt));
    expect(document.body.textContent).not.toContain('sources.cards.notReadYet');
    cleanup();

    wrap(<LastReadText entity={entity({ readElsewhereAt: ReadAt, isActive: false })} />);
    expect(document.body.textContent).toContain(formatDateTime(ReadAt));
    expect(document.body.textContent).not.toContain('sources.never');
  });
});

describe('F369: an item whose last try failed', () => {
  it('counts as failed, not as read and not as never read', () => {
    expect([inState(Refused, 'failed'), inState(Refused, 'never'), needsAttention(Refused), isDraft(Refused, undefined)]).toEqual([true, false, true, false]);
    expect([inState(Synced, 'failed'), inState({ ...Refused, isActive: false }, 'failed')]).toEqual([false, false]);
  });

  it('says beside the time that the read failed; a good one does not', () => {
    wrap(<LastReadText entity={Refused} />);
    expect(document.body.textContent).toContain(formatDateTime(ReadAt));
    expect(document.body.textContent).toContain('sources.page.lastFailed');
    cleanup();

    wrap(<LastReadText entity={Synced} />);
    expect(document.body.textContent).not.toContain('sources.page.lastFailed');
  });
});

describe('an empty log of runs', () => {
  const Other = entity({ id: 22, code: 'Points', dataSourceId: 2, dataSourceCode: 'PI_B' });
  const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  const show = (scope?: ReadScope, of: SourceEntityStatus = Synced): void => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const path = new URL(String(input), 'http://localhost').pathname;
        if (path === '/api/v1/collection-runs') return json({ items: [], nextCursor: null, totalCount: null });

        return json(path === '/api/v1/sources' ? [of, Other] : []);
      }),
    );
    wrap(scope === undefined ? <CollectionRunsPanel /> : <CollectionRunsPanel scope={scope} />);
  };

  it.each<[string, ReadScope | undefined]>([
    ['of the item', { connection: { id: 1, code: 'PI_A' }, entityId: 21 }],
    ['of its connection', { connection: { id: 1, code: 'PI_A' }, entityId: null }],
    ['of all sources', undefined],
  ])('%s says that it was read another way and when', async (_name, scope) => {
    show(scope);

    expect(await screen.findByText('⟦collectionRuns.emptyElsewhere⟧')).toBeTruthy();
    expect(document.body.textContent).toContain(`collectionRuns.emptyElsewhereHint (time=${formatDateTime(ReadAt)})`);
    expect(screen.queryByText('⟦collectionRuns.empty⟧')).toBeNull();
  });

  it('of a failed try says so and does not call it the last read (F369)', async () => {
    show(undefined, Refused);

    expect(await screen.findByText('⟦collectionRuns.emptyElsewhere⟧')).toBeTruthy();
    expect(document.body.textContent).toContain(`collectionRuns.emptyElsewhereFailedHint (time=${formatDateTime(ReadAt)})`);
    expect(document.body.textContent).not.toContain('collectionRuns.emptyElsewhereHint');
  });

  it('of what nobody read says that nothing has been read', async () => {
    show({ connection: { id: 2, code: 'PI_B' }, entityId: 22 });

    expect(await screen.findByText('⟦collectionRuns.empty⟧')).toBeTruthy();
    expect(screen.queryByText('⟦collectionRuns.emptyElsewhere⟧')).toBeNull();
  });
});
