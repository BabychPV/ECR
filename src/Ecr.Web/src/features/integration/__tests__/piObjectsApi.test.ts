import { afterEach, describe, expect, it, vi } from 'vitest';
import { fetchPiObjectColumns, previewPiObject } from '../piObjectsApi';

/**
 * `piObjectsApi.ts` — контракт майстра «Add PI data» (integ-pi-source-wizard, lane 1): адреса колонок з видом та ім'ям вʼюхи
 * (ім'я кодується — у вʼюх RTQP бувають пробіли й `&`), перегляд — `POST` з тілом як є.
 */

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('fetchPiObjectColumns', () => {
  it('вид і закодоване ім`я вʼюхи йдуть в адресу', async () => {
    const fetchMock = vi.fn(async () => json([{ name: 'ID', dataType: 'Guid', suggestedRole: 'Key' }]));
    vi.stubGlobal('fetch', fetchMock);

    const columns = await fetchPiObjectColumns(7, 'TemplateView', 'Flare & Day_V');

    const [url] = fetchMock.mock.calls[0] as unknown as [string];
    expect(url).toContain('/api/v1/data-sources/7/objects/columns?');
    expect(url).toContain('kind=TemplateView');
    expect(url).toContain('name=Flare+%26+Day_V');
    expect(columns[0]?.suggestedRole).toBe('Key');
  });
});

describe('previewPiObject', () => {
  it('POST з тілом запиту перегляду', async () => {
    const fetchMock = vi.fn(async () => json({ columns: [], rows: [], truncated: false, elapsedMs: 12 }));
    vi.stubGlobal('fetch', fetchMock);

    await previewPiObject(7, { view: 'FlareEventFull_Manual_V', sql: null, rows: 5, fromUtc: null, toUtc: null });

    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(String(url)).toContain('/api/v1/data-sources/7/objects/preview');
    expect(init.method).toBe('POST');
    expect(JSON.parse(String(init.body))).toMatchObject({ view: 'FlareEventFull_Manual_V', rows: 5 });
  });
});
