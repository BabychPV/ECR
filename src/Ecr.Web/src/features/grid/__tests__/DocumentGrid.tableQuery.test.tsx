import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '@/features/grid/autosave';
import { resetPending } from '@/features/grid/pendingStore';
import { DocumentGrid } from '@/features/grid/DocumentGrid';

/**
 * integ-table-filter-sort · AC-P (100 одночасних користувачів): дія фільтра/сортування НЕ дає жодного запиту до
 * сервера, не інвалідує й не перезапитує React Query, не міняє ключ запиту таблиці; відкриття документа не важчає
 * (рядок-запит бере метадані колонок із вже завантаженого зрізу).
 */

type Source = readonly { __rowKey?: string }[];
type Col = { prop?: string; columnProperties?: () => Record<string, string>; cellTemplate?: (h: (...a: unknown[]) => unknown, c: { model: Record<string, unknown> }) => unknown };
let lastProps: { source?: Source; columns?: Col[]; onHeaderclick?: (e: { detail: { prop: string } }) => void } = {};

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { source?: Source; columns?: Col[]; onHeaderclick?: (e: { detail: { prop: string } }) => void }) => {
    lastProps = props;
    return <div data-testid="revogrid-stub" data-order={(props.source ?? []).map((r) => r.__rowKey).join(',')} />;
  },
}));

function column(code: string, dataType: string, id: number): Record<string, unknown> {
  return {
    code, dataType, defaultValue: null, displayFormat: null, header: `H-${code}`, id, isReadOnly: false, isRequired: false,
    isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: id, unitId: null, unitSymbol: null,
  };
}

const slice = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: 202610, tableInstanceId: 1,
  columns: [column('A', 'Decimal', 1), column('N', 'String', 2)],
  rows: [['r1', '5', 'x'], ['r2', '1', 'y'], ['r3', '9', 'x'], ['r4', '3', 'z']].map(([rowKey, a, n], ordinal) => ({
    cells: { A: a, N: n }, isOrphaned: false, label: null, ordinal, rowKey, rowKind: 'Item', rowVersion: 'v1',
  })),
  formulaOverride: null,
} as unknown as TableSliceDto;

const fetchMock = vi.fn(async () => new Response(JSON.stringify(slice), { status: 200, headers: { 'Content-Type': 'application/json' } }));
let client: QueryClient;

function show(): void {
  vi.stubGlobal('fetch', fetchMock);
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={77} periodKey={202610} readOnly={false} allowsDynamicRows maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const order = (): string => screen.getByTestId('revogrid-stub').getAttribute('data-order') ?? '';
const fromUrl = (): unknown => {
  const raw = new URLSearchParams(window.location.search).get('tq');
  return raw === null ? null : JSON.parse(atob(raw.replace(/-/g, '+').replace(/_/g, '/')));
};

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  fetchMock.mockClear();
  window.sessionStorage.clear();
  window.history.replaceState(null, '', '/');
});

describe('DocumentGrid · фільтри й сортування таблиці', () => {
  it('0 запитів, 0 інвалідацій і той самий ключ запиту на кожну дію фільтра/сортування (AC-P)', async () => {
    show();
    await waitFor(() => expect(order()).toBe('r1,r2,r3,r4'));
    const opened = fetchMock.mock.calls.length;
    expect(opened).toBe(3); // ті самі 3 запити, що й до зміни (виміряно на origin/main)
    const keys = JSON.stringify(client.getQueryCache().getAll().map((q) => [q.queryKey, q.state.dataUpdateCount, q.state.fetchStatus]));
    const invalidate = vi.spyOn(client, 'invalidateQueries');
    const refetch = vi.spyOn(client, 'refetchQueries');

    // фільтр A ≥ 3 через рядок-запит
    fireEvent.click(await waitFor(() => { const el = document.querySelector('[data-tq-add]'); expect(el).not.toBeNull(); return el as HTMLElement; }));
    fireEvent.click(await screen.findByText('H-A'));
    fireEvent.change((await waitFor(() => { const el = document.querySelector('[data-tq-operator]'); expect(el).not.toBeNull(); return el; })) as HTMLSelectElement, { target: { value: 'ge' } });
    fireEvent.change(document.querySelector('[data-tq-value]') as HTMLInputElement, { target: { value: '3' } });
    fireEvent.click(document.querySelector('[data-tq-apply]') as HTMLElement);
    await waitFor(() => expect(order()).toBe('r1,r3,r4'));

    // сортування кліком по заголовку (↓ після двох кліків) і Shift-рівень
    act(() => lastProps.onHeaderclick?.({ detail: { prop: 'A' } }));
    await waitFor(() => expect(order()).toBe('r4,r1,r3'));
    const sortAttr = (code: string): string | undefined => lastProps.columns?.find((c) => c.prop === code)?.columnProperties?.()['aria-sort'];
    expect(sortAttr('A')).toBe('ascending'); // ref\08: aria-sort на відсортованій колонці, на решті — немає
    expect(sortAttr('N')).toBeUndefined();
    act(() => lastProps.onHeaderclick?.({ detail: { prop: 'A' } }));
    await waitFor(() => expect(order()).toBe('r3,r1,r4'));
    expect(sortAttr('A')).toBe('descending');

    expect(fetchMock.mock.calls.length).toBe(opened);
    expect(invalidate).not.toHaveBeenCalled();
    expect(refetch).not.toHaveBeenCalled();
    expect(JSON.stringify(client.getQueryCache().getAll().map((q) => [q.queryKey, q.state.dataUpdateCount, q.state.fetchStatus]))).toBe(keys);
    // Review #1416 (LOW): the link carries only the SORT — no filter, no typed value (history, logs, shared links).
    expect(fromUrl()).toEqual({ 77: { sort: [{ col: 'A', dir: 'desc' }] } });
    expect(JSON.parse(window.sessionStorage.getItem('ecr.tq.77') ?? '{}')).toEqual({ filters: [{ col: 'A', op: 'ge', v: '3' }], sort: [{ col: 'A', dir: 'desc' }] });

    // «Очистити все» повертає вихідний порядок — теж без запитів
    fireEvent.click(document.querySelector('[data-tq-clear]') as HTMLElement);
    await waitFor(() => expect(order()).toBe('r1,r2,r3,r4'));
    expect(sortAttr('A')).toBeUndefined();
    expect(fetchMock.mock.calls.length).toBe(opened);
    expect(new URLSearchParams(window.location.search).get('tq')).toBeNull();
  });

  it('фільтр із сеансу діє одразу; сортування з посилання (?tq=) діє, а фільтр зі значенням у посиланні — ні і з адреси зникає', async () => {
    window.sessionStorage.setItem('ecr.tq.77', JSON.stringify({ filters: [{ col: 'N', op: 'equals', v: 'x' }], sort: [] }));
    show();
    await waitFor(() => expect(order()).toBe('r1,r3'));
    expect(document.querySelector('[data-tq-count]')?.textContent).toContain('grid.query.count');
  });

  it('посилання: сортування застосовано, фільтр зі значенням (старе посилання) ігноровано й прибрано з адреси', async () => {
    const q = { 77: { filters: [{ col: 'N', op: 'equals', v: 'secret' }], sort: [{ col: 'A', dir: 'asc' }] } };
    window.history.replaceState(null, '', `/?tq=${btoa(JSON.stringify(q)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')}`);
    show();
    await waitFor(() => expect(order()).toBe('r2,r4,r1,r3'));
    await waitFor(() => expect(fromUrl()).toEqual({ 77: { sort: [{ col: 'A', dir: 'asc' }] } }));
  });

  it('рядок-група при фільтрі показує «k з n» у підписі (AC-1)', async () => {
    const grouped = {
      ...slice,
      rows: [
        { rowKey: 'g', rowKind: 'Group', label: 'Grp', cells: {} },
        ...(slice as unknown as { rows: object[] }).rows.slice(0, 3).map((row, i) => ({ ...row, label: `L${String(i)}` })),
      ],
    };
    fetchMock.mockImplementationOnce(async () => new Response(JSON.stringify(grouped), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    window.sessionStorage.setItem('ecr.tq.77', JSON.stringify({ filters: [{ col: 'A', op: 'ge', v: '5' }], sort: [] }));
    show();
    await waitFor(() => expect(order()).toBe('g,r1,r3'));
    const labelCol = lastProps.columns?.find((c) => c.prop === '__rowLabel');
    const h = (...args: unknown[]): unknown => JSON.stringify(args);
    expect(String(labelCol?.cellTemplate?.(h, { model: { __rowKey: 'g', __rowLabel: 'Grp' } }))).toContain('grid.query.groupCount');
  });
});
