import type { JSX, ReactNode } from 'react';
import { fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { PatchCellsRequest, TableSliceDto } from '@/api/types';
import { createQueryClient } from '@/app/queryClient';
import '@/features/documents/afterMove';
import { cancelAutosave, flushAutosave, registerSliceSaver } from '../autosave';
import { buildRequest, type PendingEdit } from '../cellPatchRequest';
import { useDocumentPending } from '../documentPending';
import { DocumentGrid } from '../DocumentGrid';
import { captureEdit, captureOverInFlight } from '../edits';
import { planPastedCells } from '../pastePlan';
import { editsToSaveAgain, markPendingRejected, openDocument, pendingRejections, pendingSlice, putPendingEdit, resetPending, sendableEdits } from '../pendingStore';
import { seedSlice } from '../paging/__tests__/paging.fixtures';
import { sayColumnGone } from '../paging/lateRows';
import { computedEditsOf } from '../saveErrors';
import { saveInParts } from '../saveInParts';
import { onSeen, seenCellOf } from '../seenBasis';
import { useAddRow } from '../useAddRow';
import { useCellStyles } from '../useCellStyles';
import { useDeleteRow } from '../useDeleteRow';

/**
 * F381: a page left open across a move of its project to another version of the template. The server refuses what was typed under the former
 * titles; the page holds it, reads itself anew, and sends it under the new version only when the person saves again.
 */
const Former = 10;
const Now = 11;
const warned = vi.hoisted(() => vi.fn());
vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/shared/ui/notify')>()), showWarning: warned }));
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: object) => (params === undefined ? key : `${key} ${JSON.stringify(params)}`),
}));

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { columns?: { prop?: unknown }[]; onAfteredit?: (event: { detail: unknown }) => void; onBeforeeditstart?: (event: object) => void }) => (
    <>
      <button type="button" onClick={(event) => {
        props.onBeforeeditstart?.({ detail: { prop: 'C2', model: { __rowKey: 'r1' } }, preventDefault: () => undefined });
        event.currentTarget.parentElement?.querySelector('[data-editor]')?.classList.add('edit-input-wrapper');
      }}>open editor beside</button>
      <i data-editor=""><input aria-label="editor" /></i>
      <i data-testid="columns">{(props.columns ?? []).map((shown) => String(shown.prop)).join(' ')}</i>
      <button type="button" onClick={() => props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r1' }, val: '7' } })}>type</button>
      <button type="button" onClick={() => props.onAfteredit?.({ detail: { prop: 'C2', model: { __rowKey: 'r1' }, val: '8' } })}>type beside</button>
    </>
  ),
}));

const column = (code: string, id: number): object => ({
  code, id, header: code, dataType: 'Decimal', ordinal: id, defaultValue: null, displayFormat: null, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: null, unitId: null, unitSymbol: null, precision: 18, scale: 4,
});
const sliceOf = (templateVersionId?: number): TableSliceDto => ({
  tableInstanceId: 4, periodKey: 202609, cellPermissions: {}, cellConfirmations: {},
  ...(templateVersionId === undefined ? {} : { templateVersionId }),
  columns: [column('C1', 1), column('C2', 2)],
  rows: [{ rowKey: 'r1', rowKind: 'Dynamic', rowVersion: 'v1', ordinal: 0, label: null, isOrphaned: false, cells: { C1: '1', C2: '2' } }],
} as unknown as TableSliceDto);

const edit = (shownVersion?: number, columnCode = 'C1'): PendingEdit =>
  ({ rowKey: 'r1', columnCode, value: 7, isEmpty: false, baseVersion: 'v1', ...(shownVersion === undefined ? {} : { shownVersion }) });
const signal = { rowKey: 'r1', columnCode: 'C1', raw: '7' };

afterEach(() => {
  cancelAutosave();
  resetPending();
  warned.mockClear();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('F381: the version an edit was typed under', () => {
  it('is taken from the slice whose titles were on the screen', () => {
    const slice = sliceOf(Former);

    expect(captureEdit(slice, signal)?.pending.shownVersion).toBe(Former);
    expect(captureOverInFlight(slice, { ...signal, raw: '1' }, edit(Former))?.pending.shownVersion).toBe(Former);
    const pasted = planPastedCells(slice, '7\t8.123456', { rowIndex: 0, columnIndex: 0 }, { entries: new Map(), units: undefined, unlisted: new Map() });
    expect(pasted.edits.map((cell) => cell.shownVersion)).toEqual([Former, Former]);
  });

  it('goes with the request, and without a version the field is absent', () => {
    expect(buildRequest(4, 202609, [edit(Now), edit(Now, 'C2')]).templateVersionId).toBe(Now);
    expect(buildRequest(4, 202609, [edit(), edit(Now, 'C2')]).templateVersionId).toBe(Now);
    expect('templateVersionId' in buildRequest(4, 202609, [edit()])).toBe(false);
  });

  // The version of the page may have the smaller id: a move back to an older version.
  it.each([[12, 10], [10, 12]])('of edits under %i and %i is not mixed in one request: the refused ones stay, the others are saved', async (one, other) => {
    const requests: PatchCellsRequest[] = [];
    const batch = [edit(one), edit(other, 'C2'), edit(undefined, 'C3')];
    openDocument(1);
    for (const typed of batch) putPendingEdit(4, 202609, typed);
    const outcome = await saveInParts(batch, async (part) => {
      const request = buildRequest(4, 202609, part);
      requests.push(request);

      return request.templateVersionId === 10 ? 'saved' : 'refused';
    }, { tableInstanceId: 4, periodKey: 202609, slice: () => undefined });

    expect(requests.map((request) => [request.templateVersionId, request.rows[0]?.cells.map((cell) => cell.columnCode)]))
      .toEqual([[one, ['C1', 'C3']], [other, ['C2']]]);
    expect(outcome).toMatchObject({ total: 3, saved: one === 10 ? 2 : 1, stoppedBy: 'refused', failedPart: one === 10 ? 1 : 0 });
  });

  it.each([
    ['corrected', (): void => { putPendingEdit(4, 202609, { ...edit(Now, 'C2'), value: 9 }); }, { superseded: 1, stoppedBy: null }],
    ['left behind with its document', (): void => { openDocument(2); }, { superseded: 0, stoppedBy: 'left', failedPart: 1 }],
  ])('of the second save is not sent when it was %s during the first', async (_case, meanwhile, expected) => {
    openDocument(1);
    const batch = [edit(Former), edit(Now, 'C2')];
    for (const typed of batch) putPendingEdit(4, 202609, typed);
    const sent: (number | null | undefined)[] = [];
    const outcome = await saveInParts(batch, async (part) => {
      sent.push(buildRequest(4, 202609, part).templateVersionId);
      meanwhile();

      return 'saved';
    }, { tableInstanceId: 4, periodKey: 202609, slice: () => undefined });

    expect(sent).toEqual([Former]);
    expect(outcome).toMatchObject({ total: 2, saved: 1, ...expected });
  });

  it('keeps an edit from before the move out of the batch, and the others of the row go', () => {
    const { send, blocked, summary } = computedEditsOf(sliceOf(Now), [edit(Former), edit(Now, 'C2')]);

    expect(send).toEqual([edit(Now, 'C2')]);
    expect(blocked.map((mark) => [mark.edit.columnCode, mark.former])).toEqual([['C1', true]]);
    expect(summary).toContain('grid.typedBeforeMove');
    expect(computedEditsOf(sliceOf(), [edit(Former)]).send).toHaveLength(1);
    expect(computedEditsOf(sliceOf(Now), [edit()]).send).toHaveLength(1);
  });

  it('is that of the moment the editor opened, whatever has been read under it since', () => {
    const under = (seen: TableSliceDto, now: TableSliceDto, raw = '7'): PendingEdit | undefined => {
      const opened = seenCellOf(seen, 'r1', 'C1', undefined);
      const captured = captureEdit(now, { ...signal, raw });

      return captured === null ? undefined : onSeen(now, captured, opened)?.pending;
    };
    const otherNumber = { ...sliceOf(Now), rows: [{ ...sliceOf(Now).rows[0]!, cells: { C1: '5', C2: '2' }, rowVersion: 'v2' }] } as TableSliceDto;

    expect(under(sliceOf(Former), sliceOf(Now))?.shownVersion).toBe(Former);
    expect(under(sliceOf(Former), otherNumber)).toMatchObject({ shownVersion: Former, before: '1', baseVersion: 'v1' });
    expect(under(sliceOf(Now), sliceOf(Now))?.shownVersion).toBe(Now);
  });

  it('is renewed by «save again» only for what was held because of the move', () => {
    openDocument(1);
    putPendingEdit(4, 202609, edit(Former));
    putPendingEdit(4, 202609, edit(Former, 'C2'));
    markPendingRejected(4, 202609, [{ edit: edit(Former), message: 'moved', scope: 'cell', former: true }]);

    expect(editsToSaveAgain(4, 202609, undefined).map((cell) => cell.shownVersion)).toEqual([Former, Former]);
    expect(editsToSaveAgain(4, 202609, Now).map((cell) => cell.shownVersion)).toEqual([Now, Former]);
    expect(pendingRejections(4, 202609).size).toBe(0);
  });

  it('goes with a colour, an added and a deleted row as well', async () => {
    const calls: [string, RequestInit][] = [];
    vi.stubGlobal('fetch', vi.fn(async (input: unknown, init: RequestInit) => {
      calls.push([String(input), init]);

      return new Response(JSON.stringify({ rowKey: 'new' }), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }));
    const client = new QueryClient();
    const wrapper = ({ children }: { children: ReactNode }): JSX.Element => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
    const add = renderHook(() => useAddRow(1, 4, vi.fn(), 202609), { wrapper }).result;
    const remove = renderHook(() => useDeleteRow(1, 4, 202609, vi.fn()), { wrapper }).result;

    add.current.mutate(Former);
    await waitFor(() => expect(add.current.isSuccess).toBe(true));
    remove.current.mutate({ rowKey: 'r1', shownVersion: Former });
    await waitFor(() => expect(remove.current.isSuccess).toBe(true));
    seedSlice(client, sliceOf(Former));
    const colour = renderHook(() => useCellStyles(1, 4, 202609), { wrapper }).result;
    colour.current.mutate({ cells: [{ rowKey: 'r1', columnCode: 'C1', backgroundHex: '#ffee00', foregroundHex: null, isBold: null }] as never });
    await waitFor(() => expect(colour.current.isSuccess).toBe(true));

    const bodyOf = (part: string): unknown => JSON.parse(String(calls.find(([url]) => url.endsWith(part))?.[1].body));
    expect(bodyOf('/documents/1/rows')).toMatchObject({ templateVersionId: Former });
    expect(bodyOf('/cell-styles')).toMatchObject({ templateVersionId: Former });
    expect(calls.map(([url]) => url)).toContain(`/api/v1/documents/1/tables/4/rows/r1?templateVersionId=${String(Former)}`);
  });

  it.each([['known', true], ['not loaded', false]])('does not leave with the page (columns %s): nothing is sent, the browser asks', (_case, loaded) => {
    const client = new QueryClient();
    if (loaded) seedSlice(client, sliceOf(Now));
    vi.useFakeTimers();
    const fetchMock = vi.fn(() => Promise.resolve(new Response('{}')));
    vi.stubGlobal('fetch', fetchMock);
    const wrapper = ({ children }: { children: ReactNode }): JSX.Element => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
    const { unmount } = renderHook(() => useDocumentPending(1), { wrapper });
    const off = registerSliceSaver(4, 202609, () => undefined);
    putPendingEdit(4, 202609, edit(Former));
    if (!loaded) putPendingEdit(4, 202609, edit(Now, 'C2'));

    const leaving = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(leaving);
    window.dispatchEvent(new Event('pagehide'));

    expect(leaving.defaultPrevented).toBe(true);
    expect(fetchMock).not.toHaveBeenCalled();
    off();
    unmount();
  });
});

describe('F381: the grid of a page left open across a move', () => {
  interface Sent { readonly templateVersionId?: number; readonly rows: { readonly cells: { readonly columnCode: string }[] }[] }

  function open(moved: boolean, added: unknown[] = [], client = createQueryClient(), renewed = sliceOf(Now)): Sent[] {
    const sent: Sent[] = [];
    let served = Former;
    vi.stubGlobal('fetch', vi.fn(async (input: unknown, init?: RequestInit) => {
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': status < 400 ? 'application/json' : 'application/problem+json' } });
      if (init?.method === 'PATCH' && String(input).endsWith('/cells')) {
        const body = JSON.parse(String(init.body)) as Sent;
        sent.push(body);
        if (!moved || body.templateVersionId === Now) return json({ appliedCells: 1, rowVersions: { r1: 'v2' }, recalculationJobId: null, outOfWindow: [], validation: [] });
        served = Now;

        return json({ title: 'Conflict', status: 409, errorCode: 'ECR-DOC-4091', correlationId: 'c-1', messageKey: 'err.ECR-DOC-4091.structureChanged' }, 409);
      }

      if (init?.method === 'POST' && String(input).endsWith('/rows')) {
        added.push(JSON.parse(String(init.body)));

        return json({ rowKey: 'new' });
      }

      return json(String(input).includes('/tables/4') ? (served === Now ? renewed : sliceOf(Former)) : []);
    }));
    openDocument(1);
    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <DocumentGrid documentId={1} tableInstanceId={4} tableDefId={1} periodKey={202609} readOnly={false} allowsDynamicRows maxDynamicRows={null} />
        </QueryClientProvider>
      </MantineProvider>,
    );

    return sent;
  }

  it('says the version also with a step back and with the button of a new row', async () => {
    const added: unknown[] = [];
    const sent = open(false, added);
    fireEvent.click(await screen.findByRole('button', { name: 'type' }));
    await waitFor(() => expect([sent.length, pendingSlice(4, 202609).size]).toEqual([1, 0]), { timeout: 5_000 });

    fireEvent.click(screen.getByRole('button', { name: /grid\.undo/ }));
    await waitFor(() => expect(sent).toHaveLength(2), { timeout: 5_000 });
    expect(sent.map((request) => request.templateVersionId)).toEqual([Former, Former]);

    fireEvent.click(screen.getAllByRole('button', { name: /grid\.addRow/ })[0]!);
    await waitFor(() => expect(added).toMatchObject([{ templateVersionId: Former }]), { timeout: 5_000 });
  });

  it('is refused, holds the number, reads the new version by itself, and sends it only after «save again»', async () => {
    const sent = open(true);
    fireEvent.click(await screen.findByRole('button', { name: 'type' }));

    const undo = (): HTMLElement => screen.getByRole('button', { name: /grid\.undo/ });
    expect(undo().hasAttribute('disabled')).toBe(false);
    await waitFor(() => expect(sent.map((request) => request.templateVersionId)).toEqual([Former]), { timeout: 5_000 });
    await waitFor(() => expect(pendingRejections(4, 202609).get('r1:C1')?.former).toBe(true));

    // The page is of the new version by itself: a step back would put the former number into the new column, so there is none; a new number of the same row goes under it, and the held one stays.
    await waitFor(() => expect(undo().hasAttribute('disabled')).toBe(true), { timeout: 5_000 });
    await waitFor(() => {
      fireEvent.click(screen.getByRole('button', { name: 'type beside' }));
      expect(pendingSlice(4, 202609).get('r1:C2')?.shownVersion).toBe(Now);
    }, { timeout: 5_000 });
    flushAutosave();
    await waitFor(() => expect(sent.at(-1)?.templateVersionId).toBe(Now), { timeout: 5_000 });
    expect(sent.at(-1)?.rows[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C2']);
    expect(pendingSlice(4, 202609).get('r1:C1')?.shownVersion).toBe(Former);
    expect(sendableEdits(4, 202609)).toHaveLength(0);

    fireEvent.click(await screen.findByTestId('grid-retry-save'));
    await waitFor(() => expect(pendingSlice(4, 202609).size).toBe(0), { timeout: 5_000 });
    expect(sent.at(-1)?.templateVersionId).toBe(Now);
    expect(sent.at(-1)?.rows[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C1']);
  });

  it('keeps the former version on a number whose editor was open while the table was read anew', async () => {
    const client = createQueryClient();
    const sent = open(true, [], client);
    fireEvent.click(await screen.findByRole('button', { name: 'open editor beside' }));
    fireEvent.click(screen.getByRole('button', { name: 'type' }));
    // The refusal itself waits for the editor to close (`afterMove`); any other reading of the table does not. The step back is gone: the columns are of the new version.
    await waitFor(() => expect(pendingRejections(4, 202609).get('r1:C1')?.former).toBe(true), { timeout: 5_000 });
    void client.invalidateQueries();
    await waitFor(() => expect(screen.getByRole('button', { name: /grid\.undo/ }).hasAttribute('disabled')).toBe(true), { timeout: 5_000 });

    fireEvent.click(screen.getByRole('button', { name: 'type beside' }));
    expect(pendingSlice(4, 202609).get('r1:C2')).toMatchObject({ value: '8', shownVersion: Former });
    flushAutosave();
    await waitFor(() => expect(pendingRejections(4, 202609).get('r1:C2')?.former).toBe(true), { timeout: 5_000 });
    expect(sent.map((request) => request.templateVersionId)).toEqual([Former]);
    expect(pendingSlice(4, 202609).get('r1:C2')?.value).toBe('8');
  });

  // The columns wait for the editor to close as the rows do: the grid finds the edited cell by its place, so the number would go into the neighbour.
  it.each<[string, TableSliceDto]>([
    ['is gone', { ...sliceOf(Now), columns: [column('C1', 1)] } as TableSliceDto],
    ['is closed for editing', { ...sliceOf(Now), columns: [column('C1', 1), { ...column('C2', 2), isReadOnly: true }] } as TableSliceDto],
  ])('says what was typed when the column %s since the editor was opened', async (_case, renewed) => {
    const client = createQueryClient();
    const sent = open(true, [], client, renewed);
    fireEvent.click(await screen.findByRole('button', { name: 'open editor beside' }));
    fireEvent.click(screen.getByRole('button', { name: 'type' }));
    await waitFor(() => expect(pendingRejections(4, 202609).get('r1:C1')?.former).toBe(true), { timeout: 5_000 });
    void client.invalidateQueries();
    await waitFor(() => expect(screen.getByRole('button', { name: /grid\.undo/ }).hasAttribute('disabled')).toBe(true), { timeout: 5_000 });
    expect(screen.getByTestId('columns').textContent).toContain('C1 C2');

    fireEvent.focusIn(screen.getByLabelText('editor'));
    fireEvent.input(screen.getByLabelText('editor'), { target: { value: '8' } });
    fireEvent.click(screen.getByRole('button', { name: 'type beside' }));
    await waitFor(() => expect(warned.mock.calls.map(([text]) => String(text)).filter((text) => text.includes('typedColumnGone')))
      .toEqual(['grid.typedColumnGone {"value":"8","column":"C2"}']), { timeout: 5_000 });
    expect(pendingSlice(4, 202609).has('r1:C2')).toBe(false);
    expect(sent).toHaveLength(1);

    document.querySelector('.edit-input-wrapper')?.classList.remove('edit-input-wrapper');
    if (renewed.columns.length === 1) await waitFor(() => expect(screen.getByTestId('columns').textContent).not.toContain('C2'), { timeout: 5_000 });
  });

  it('says nothing about a value that was left as it was', () => {
    const seen = seenCellOf(sliceOf(Former), 'r1', 'C2', undefined);
    const gone = { ...sliceOf(Now), columns: [column('C1', 1)] } as TableSliceDto;
    sayColumnGone(gone, { rowKey: 'r1', columnCode: 'C2', raw: '2.000', seen });
    sayColumnGone(sliceOf(Now), { rowKey: 'r1', columnCode: 'C2', raw: '9', seen });
    expect(warned).not.toHaveBeenCalled();

    sayColumnGone(gone, { rowKey: 'r1', columnCode: 'C2', raw: '', seen });
    expect(warned).toHaveBeenCalledTimes(1);
  });
});
