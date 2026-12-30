import type { JSX } from 'react';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, useMutation, useQuery } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { createQueryClient } from '@/app/queryClient';
// Loaded beforehand: the application loads it only when a move is over, and a module does not load under fake timers.
import '@/features/documents/afterMove';
import { patchCells } from '@/features/grid/cellPatchRequest';
import { openDocument, pendingRejections, pendingSlices, putPendingEdit, resetPending, sendableEdits } from '@/features/grid/pendingStore';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';

/**
 * F380: a page opened while its project is being moved is filled by itself when the move is over. The real client of the application and the
 * real `apiFetch`; only the network is replaced.
 */
type Answer = () => Response | Promise<Response>;
const json = (body: unknown, status: number): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': status < 400 ? 'application/json' : 'application/problem+json' } });
const refused = (status: number, errorCode: string, messageKey: string, details: object = {}): Answer => () =>
  json({ title: 'Refused', status, errorCode, correlationId: 'c-1', messageKey, ...details }, status);
const movingOf = (projectId: string): Answer => refused(409, 'ECR-DOC-4091', 'err.ECR-DOC-4091.structureChanging', { projectId, documentId: '7' });
const moving = movingOf('1');
const ok: Answer = () => json(['read'], 200);

let answers: Record<string, Answer> = {};
let asked: string[] = [];
let hidden = false;

const realTimeout = setTimeout;
const after = (ms: number): Promise<void> => act(async () => {
  await vi.advanceTimersByTimeAsync(ms);
  // `import()` of a loaded module ends in real turns, not in fake time.
  for (let turn = 0; turn < 5; turn += 1) {
    await new Promise((resolve) => realTimeout(resolve, 0));
    await vi.advanceTimersByTimeAsync(0);
  }
});

function Part({ name, retry }: { readonly name: string; readonly retry?: false }): JSX.Element {
  const read = useQuery({ queryKey: [name], queryFn: () => apiFetch<string[]>(`/api/v1/${name}`), ...(retry === undefined ? {} : { retry }) });

  return (
    <section aria-label={name}>
      <AsyncBoundary isPending={read.isPending} error={read.error} data={read.data} onRetry={() => void read.refetch()}>
        {(items) => <label>{items.join()}<input /></label>}
      </AsyncBoundary>
    </section>
  );
}

/** A grid as the cache sees it: its slice is fresh for five minutes, so nobody asks for it during the move. */
function Grid(): JSX.Element {
  const slice = useQuery({ queryKey: queryKeys.slices.one(5, 209901), queryFn: () => apiFetch<{ title: string }>('/api/v1/slice') });

  return <h2>{slice.data?.title}</h2>;
}

function Saving(): JSX.Element {
  const save = useMutation({ mutationFn: () => apiFetch('/api/v1/save', { method: 'POST' }), meta: { handled: true } });

  return <><button onClick={() => save.mutate()}>save</button><ErrorAlert error={save.error} /></>;
}

async function show(page: JSX.Element): Promise<{ client: ReturnType<typeof createQueryClient>; close: () => void }> {
  const client = createQueryClient();
  const { unmount } = render(<MantineProvider><QueryClientProvider client={client}>{page}</QueryClientProvider></MantineProvider>);
  await after(50);

  return { client, close: unmount };
}

beforeEach(() => {
  vi.useFakeTimers();
  // The middle of the ±20 % spread: the pauses are exactly 2, 4, 8 and 15 s.
  vi.spyOn(Math, 'random').mockReturnValue(0.5);
  answers = {};
  asked = [];
  hidden = false;
  vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => (hidden ? 'hidden' : 'visible'));
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
    const name = String(input).replace(/^.*\/api\/v1\//, '');
    asked.push(name);

    return Promise.resolve((answers[name] ?? ok)());
  }));
});

afterEach(() => {
  cleanup();
  resetPending();
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('F380: readings of a project that is being moved', () => {
  it('asks again after 2, 4, 8, 15 and 15 s, one question for all parts, and then fills every part', async () => {
    answers = { card: moving, tables: moving };
    await show(<><Part name="card" /><Part name="tables" retry={false} /></>);
    expect(asked).toEqual(['card', 'tables']);
    expect(screen.getAllByTestId('project-moving')).toHaveLength(2);
    expect(screen.queryByRole('alert')).toBeNull();

    for (const [pause, count] of [[2_000, 3], [4_000, 4], [8_000, 5], [15_000, 6], [15_000, 7]] as const) {
      await after(pause - 200);
      expect(asked).toHaveLength(count - 1);
      await after(200);
      expect(asked).toHaveLength(count);
      // The line stays: the screen does not blink at each question.
      expect(screen.getAllByTestId('project-moving')).toHaveLength(2);
    }

    answers = {};
    await after(15_100);
    expect(screen.getAllByText('read')).toHaveLength(2);
    expect(screen.queryByTestId('project-moving')).toBeNull();

    const read = asked.length;
    await after(120_000);
    expect(asked).toHaveLength(read);
  });

  it.each([
    ['403', refused(403, 'ECR-AUTH-0403', 'err.ECR-AUTH-0403')],
    ['404', refused(404, 'ECR-DOC-0404', 'err.ECR-DOC-0404')],
    ['409 of the same code: the structure was changed', refused(409, 'ECR-DOC-4091', 'err.ECR-DOC-4091.structureChanged')],
  ])('does not repeat a final refusal: %s', async (_, answer) => {
    answers = { card: answer };
    await show(<Part name="card" />);
    await after(120_000);

    expect(asked).toEqual(['card']);
    expect(screen.queryByTestId('project-moving')).toBeNull();
  });

  it('a final refusal after the move is shown and not repeated', async () => {
    answers = { card: moving };
    await show(<Part name="card" />);
    answers = { card: refused(409, 'ECR-DOC-4091', 'err.ECR-DOC-4091.structureChanged') };
    await after(2_100);
    const read = asked.length;
    await after(120_000);

    expect(asked).toHaveLength(read);
    expect(screen.queryByTestId('project-moving')).toBeNull();
    expect(screen.getByRole('alert')).toBeTruthy();
  });

  it('stops when the page is closed', async () => {
    answers = { card: moving };
    const { close } = await show(<Part name="card" />);
    await after(2_100);
    expect(asked).toHaveLength(2);
    close();
    await after(120_000);

    expect(asked).toHaveLength(2);
  });

  it('a hidden tab asks nothing, and asks at once when it is shown', async () => {
    answers = { card: moving };
    await show(<Part name="card" />);
    hidden = true;
    await after(120_000);
    expect(asked).toHaveLength(1);

    answers = {};
    hidden = false;
    // Only `document`: the window event would also wake the queries themselves.
    act(() => { document.dispatchEvent(new Event('visibilitychange')); });
    await after(100);
    expect(screen.getByText('read')).toBeTruthy();
  });

  it('an ill server says nothing about the move: it goes on waiting', async () => {
    answers = { card: moving };
    await show(<Part name="card" />);
    answers = { card: refused(503, 'ECR-SYS-0503', 'err.ECR-SYS-0503.databaseBusy') };
    await after(2_100);
    expect(screen.getByTestId('project-moving')).toBeTruthy();
    answers = {};
    await after(4_100);

    expect(screen.getByText('read')).toBeTruthy();
  });

  it('what was read before stays with what was typed into it', async () => {
    const { client } = await show(<Part name="card" />);
    fireEvent.change(screen.getByRole('textbox'), { target: { value: 'typed' } });
    answers = { card: moving };
    await act(async () => { void client.refetchQueries(); await vi.advanceTimersByTimeAsync(50); });
    expect(document.querySelector('[data-not-read-again]')?.textContent).toContain('common.projectMovingKept');
    answers = {};
    await after(2_100);

    expect(document.querySelector('[data-not-read-again]')).toBeNull();
    expect(screen.getByRole<HTMLInputElement>('textbox').value).toBe('typed');
  });

  it('a refused saving is not repeated and is told as before', async () => {
    answers = { save: moving };
    await show(<Saving />);
    fireEvent.click(screen.getByRole('button', { name: 'save' }));
    await after(120_000);

    expect(asked).toEqual(['save']);
    expect(screen.getByRole('alert')).toBeTruthy();
    expect(screen.queryByTestId('project-moving')).toBeNull();
  });

  it('N1: what was not refused is read anew too, nothing is sent meanwhile, and what was typed is held', async () => {
    const edit = { rowKey: 'R1', columnCode: 'V', value: '12', isEmpty: false, baseVersion: 'AA==' };
    answers = { slice: () => json({ title: 'Old title' }, 200) };
    const { client } = await show(<><Part name="card" /><Grid /></>);
    openDocument(7);
    answers = { card: moving, slice: () => json({ title: 'New title' }, 200) };
    await act(async () => { void client.refetchQueries({ queryKey: ['card'] }); await vi.advanceTimersByTimeAsync(50); });
    expect(screen.getByRole('heading').textContent).toBe('Old title');

    act(() => putPendingEdit(5, 209901, edit));
    const sent = asked.length;
    await expect(patchCells(7, { tableInstanceId: 5, periodKey: 209901, rows: [] } as unknown as Parameters<typeof patchCells>[1])).rejects.toThrow();
    expect(asked).toHaveLength(sent);

    delete answers['card'];
    await after(2_100);
    expect(screen.getByRole('heading').textContent).toBe('New title');
    expect(document.querySelector('[data-not-read-again]')).toBeNull();
    expect(pendingSlices()[0]?.edits).toEqual([edit]);
    expect(sendableEdits(5, 209901)).toEqual([]);
    expect([...pendingRejections(5, 209901).values()][0]?.message).toContain('grid.typedBeforeMove');

    // The move is over: savings go again.
    await patchCells(7, { tableInstanceId: 5, periodKey: 209901, rows: [] } as unknown as Parameters<typeof patchCells>[1]);
    expect(asked.at(-1)).toBe('documents/7/cells');
  });

  it('N3: of two moving projects the finished one does not wait for the other', async () => {
    answers = { first: movingOf('1'), second: movingOf('2') };
    await show(<><Part name="first" /><Part name="second" /></>);
    delete answers['second'];
    await after(2_100);

    expect(screen.getByRole('region', { name: 'second' }).textContent).toContain('read');
    expect(screen.getAllByTestId('project-moving')).toHaveLength(1);
    expect(asked.filter((name) => name === 'first')).toHaveLength(2);
  });

  it('N4: after five minutes the code, the correlation id and Retry are there again, and it goes on asking', async () => {
    answers = { card: moving };
    await show(<Part name="card" />);
    await after(4 * 60_000);
    expect(screen.queryByRole('alert')).toBeNull();
    await after(61_000);
    const alert = screen.getByRole('alert');
    expect(alert.textContent).toContain('ECR-DOC-4091');
    expect(alert.textContent).toContain('c-1');
    expect(alert.textContent).toContain('common.projectMoving');
    expect(screen.getByRole('button')).toBeTruthy();

    answers = {};
    await after(16_000);
    expect(screen.getByText('read')).toBeTruthy();
  });

  it('N5: a question that hangs does not stop the next one', async () => {
    answers = { card: moving };
    await show(<Part name="card" />);
    answers = { card: () => new Promise<Response>(() => undefined) };
    await after(2_100);
    expect(asked).toHaveLength(2);
    answers = {};
    await after(15_000 + 4_100);

    expect(screen.getByText('read')).toBeTruthy();
  });
});
