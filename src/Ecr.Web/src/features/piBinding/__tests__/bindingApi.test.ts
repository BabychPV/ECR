import { beforeEach, describe, expect, it, vi } from 'vitest';

const apiFetch = vi.fn<(path: string, init?: RequestInit) => Promise<unknown>>();
vi.mock('@/api/client', () => ({
  apiFetch: (path: string, init?: RequestInit) => apiFetch(path, init),
}));

import {
  createCellBindings,
  deactivateCellBinding,
  fetchCellBindingSupport,
  fetchCellBindings,
  previewCellWindow,
  updateCellBinding,
} from '../bindingApi';

/** Method and address of the first `apiFetch` call — what the server sees. */
function firstCall(): { line: string; init: RequestInit | undefined } {
  const [path, init] = apiFetch.mock.calls[0]!;

  return { line: `${init?.method ?? 'GET'} ${path}`, init };
}

const window26 = {
  kind: 'Custom',
  startMonthOffset: -1,
  startDay: 26,
  startHour: 0,
  endMonthOffset: 0,
  endDay: 26,
  endHour: 0,
} as const;

describe('features/piBinding/bindingApi', () => {
  beforeEach(() => {
    apiFetch.mockReset();
    apiFetch.mockResolvedValue(undefined);
  });

  it('integ-pi-binding-next AC-1: binding support — GET /api/v1/tables/{id}/cell-binding-support', async () => {
    await fetchCellBindingSupport(40);

    expect(firstCall().line).toBe('GET /api/v1/tables/40/cell-binding-support');
  });

  it('D-603: перелік прив\'язок таблиці — GET /api/v1/tables/{id}/cell-bindings', async () => {
    await fetchCellBindings(40);

    expect(firstCall().line).toBe('GET /api/v1/tables/40/cell-bindings');
  });

  it('D-603: прив\'язка M1..M12 рядка — POST з тілом як є, JSON', async () => {
    await createCellBindings({
      rowKey: 'FLARE_01',
      columnDefIds: [101, 102, 103],
      sourceEntityId: 7,
      sourceField: 'Flare_01.Volume',
      aggregation: 'TimeWeightedAvg',
      isStep: false,
      window: window26,
      allowManualOverride: null,
      dryRun: true,
    });

    const { line, init } = firstCall();
    expect(line).toBe('POST /api/v1/cell-bindings');
    expect(new Headers(init?.headers).get('Content-Type')).toBe('application/json');
    expect(JSON.parse(String(init?.body))).toMatchObject({ columnDefIds: [101, 102, 103], dryRun: true, window: { startDay: 26 } });
  });

  it('D-603: зміна — PUT з rowVersion, зняття — DELETE за id', async () => {
    await updateCellBinding(5, {
      aggregation: 'Sum',
      isStep: true,
      window: null,
      allowManualOverride: false,
      rowVersion: '0000000000000ABC',
    });

    const put = firstCall();
    expect(put.line).toBe('PUT /api/v1/cell-bindings/5');
    expect(JSON.parse(String(put.init?.body))).toMatchObject({ aggregation: 'Sum', rowVersion: '0000000000000ABC' });

    apiFetch.mockClear();
    await deactivateCellBinding(5);
    expect(firstCall().line).toBe('DELETE /api/v1/cell-bindings/5');
  });

  it('D-603: межі вікна на рік — POST /api/v1/cell-bindings/window-preview', async () => {
    await previewCellWindow({ year: 2026, window: window26, tableDefId: 40 });

    const { line, init } = firstCall();
    expect(line).toBe('POST /api/v1/cell-bindings/window-preview');
    expect(JSON.parse(String(init?.body))).toEqual({ year: 2026, window: window26, tableDefId: 40 });
  });
});
