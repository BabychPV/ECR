import { afterEach, describe, expect, it, vi } from 'vitest';
import { addPiInputToStream, dryRunPiSource, fetchPiStreamFromRoles } from '../piWizardApi';

/**
 * `piWizardApi.ts` — контракт майстра «Add PI data» (integ-pi-source-wizard, lanes 4–5): пробне читання — `POST` з
 * місяцями як є, поля потоку з ролей — `GET`, «Add input from PI» — `POST` з ідентифікатором сутності.
 */

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('dryRunPiSource', () => {
  it('POST з місяцями й словниками', async () => {
    const fetchMock = vi.fn(async () =>
      json({ sourceEntityId: 31, timeZoneId: 'Asia/Atyrau', maxEventsPerMonth: 5000, months: [], elapsedMs: 9 }),
    );
    vi.stubGlobal('fetch', fetchMock);

    const result = await dryRunPiSource(31, {
      fromMonth: '2026-10',
      toMonth: '2026-12',
      dimensions: [{ columnName: 'Flare', registryDefId: 9 }],
    });

    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(String(url)).toContain('/api/v1/sources/31/dry-run');
    expect(init.method).toBe('POST');
    expect(JSON.parse(String(init.body))).toMatchObject({ fromMonth: '2026-10', toMonth: '2026-12' });
    expect(result.timeZoneId).toBe('Asia/Atyrau');
  });
});

describe('fetchPiStreamFromRoles / addPiInputToStream', () => {
  it('GET полів потоку і POST входу з ідентифікатором сутності', async () => {
    const fetchMock = vi.fn(async () => json({ eventIdColumn: 'ID' }));
    vi.stubGlobal('fetch', fetchMock);

    await fetchPiStreamFromRoles(31);
    await addPiInputToStream(7, 31);

    const [getUrl, getInit] = fetchMock.mock.calls[0] as unknown as [string, RequestInit | undefined];
    expect(String(getUrl)).toContain('/api/v1/sources/31/stream-config');
    expect(getInit?.method ?? 'GET').toBe('GET');
    const [postUrl, postInit] = fetchMock.mock.calls[1] as unknown as [string, RequestInit];
    expect(String(postUrl)).toContain('/api/v1/calc-subjects/7/inputs');
    expect(postInit.method).toBe('POST');
    expect(JSON.parse(String(postInit.body))).toEqual({ sourceEntityId: 31 });
  });
});
