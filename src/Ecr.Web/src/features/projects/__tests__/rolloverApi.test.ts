import { describe, it, expect, vi, afterEach } from 'vitest';
import {
  createNextYearProject,
  fetchProjectRollover,
  fetchProjectRolloverSettings,
  saveProjectRolloverDefaults,
  rolloverMessageText,
  saveProjectRolloverSettings,
} from '@/features/projects/rolloverApi';
import { loadCatalog } from '@/shared/i18n';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (етап 5): типізовані виклики переходу року (екранів ще немає). Кожен виклик — своя адреса, метод і
 * тіло; переплутаний метод чи поле тіла — червоне.
 */
afterEach(() => vi.unstubAllGlobals());

function stubFetch() {
  const fetchMock = vi.fn(
    async () => new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } }),
  );
  vi.stubGlobal('fetch', fetchMock);

  return fetchMock;
}

function callOf(fetchMock: ReturnType<typeof stubFetch>): { url: string; method: string; body: unknown } {
  const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit | undefined];

  return {
    url: String(url),
    method: init?.method ?? 'GET',
    body: typeof init?.body === 'string' ? (JSON.parse(init.body) as unknown) : undefined,
  };
}

describe('rolloverApi', () => {
  it('fetchProjectRollover: GET …/rollover без тіла', async () => {
    const fetchMock = stubFetch();

    await fetchProjectRollover(7);

    const call = callOf(fetchMock);
    expect(call.url).toMatch(/\/api\/v1\/projects\/7\/rollover$/);
    expect(call.method).toBe('GET');
    expect(call.body).toBeUndefined();
  });

  it('createNextYearProject: POST …/rollover; без коду — null (код за правилом)', async () => {
    const fetchMock = stubFetch();

    await createNextYearProject(7);

    const call = callOf(fetchMock);
    expect(call.url).toMatch(/\/api\/v1\/projects\/7\/rollover$/);
    expect(call.method).toBe('POST');
    expect(call.body).toEqual({ code: null });
  });

  it('createNextYearProject: явний код іде в тілі', async () => {
    const fetchMock = stubFetch();

    await createNextYearProject(7, 'LAND_2027');

    expect(callOf(fetchMock).body).toEqual({ code: 'LAND_2027' });
  });

  it('saveProjectRolloverSettings: PUT …/rollover/settings; null — «як у системі»', async () => {
    const fetchMock = stubFetch();

    await saveProjectRolloverSettings(7, { enabled: null, leadDays: 30 });

    const call = callOf(fetchMock);
    expect(call.url).toMatch(/\/api\/v1\/projects\/7\/rollover\/settings$/);
    expect(call.method).toBe('PUT');
    expect(call.body).toEqual({ enabled: null, leadDays: 30 });
  });

  it('fetchProjectRolloverSettings: GET /settings/project-rollover без тіла', async () => {
    const fetchMock = stubFetch();

    await fetchProjectRolloverSettings();

    const call = callOf(fetchMock);
    expect(call.url).toMatch(/\/api\/v1\/settings\/project-rollover$/);
    expect(call.method).toBe('GET');
    expect(call.body).toBeUndefined();
  });

  it('saveProjectRolloverDefaults: PUT /settings/project-rollover з перемикачем, N і K', async () => {
    const fetchMock = stubFetch();

    await saveProjectRolloverDefaults({ enabled: false, leadDays: 45, reminderDays: 7 });

    const call = callOf(fetchMock);
    expect(call.url).toMatch(/\/api\/v1\/settings\/project-rollover$/);
    expect(call.method).toBe('PUT');
    expect(call.body).toEqual({ enabled: false, leadDays: 45, reminderDays: 7 });
  });
});

/**
 * ✎ 15.12: пояснення переходу року мовою інтерфейсу за `messageKey` (справжній en-каталог сіда); старий рядок без ключа і
 * ключ, якого немає в каталозі, — запасний `message`.
 */
describe('rolloverMessageText', () => {
  async function catalog(): Promise<void> {
    const strings: Record<string, string> = {};
    for (const row of readSeedEnCatalog().matchAll(/\(N'([^']+)',\s*N'[a-z]{2}',\s*N'((?:[^']|'')*)'/g)) {
      strings[row[1] ?? ''] = (row[2] ?? '').replace(/''/g, "'");
    }
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      })),
    );
    await loadCatalog('en', 'private');
  }

  it('ключ із параметрами — текст каталогу; без ключа чи з невідомим ключем — message', async () => {
    await catalog();

    expect(
      rolloverMessageText({
        message: 'fallback',
        messageKey: 'projects.rollover.message.codeTaken',
        messageParams: { code: 'LAND_2027' },
      }),
    ).toBe('Code LAND_2027 is already in use: the next-year project seems to exist');
    expect(rolloverMessageText({ message: 'Old free text', messageKey: null, messageParams: null })).toBe('Old free text');
    expect(
      rolloverMessageText({ message: 'fallback', messageKey: 'projects.rollover.message.future', messageParams: null }),
    ).toBe('fallback');
    expect(rolloverMessageText({ message: null })).toBeNull();
  });
});
