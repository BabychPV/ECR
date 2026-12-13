import { describe, it, expect, vi, afterEach } from 'vitest';
import {
  changeProjectWindow,
  fetchProjectWindowSettings,
  previewProjectWindow,
  previewProjectWindowSettings,
  saveProjectWindowSettings,
  setProjectOwner,
  setProjectTemplateRule,
} from '@/features/projects/windowApi';

/**
 * ✎ project-window (етап 2): типізовані виклики дій над вікном (екранів ще немає). Кожен виклик — своя адреса, метод і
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

describe('windowApi', () => {
  it('previewProjectWindow: POST …/window/preview; null — «як у системі»', async () => {
    const fetchMock = stubFetch();

    await previewProjectWindow(7, null);

    const call = callOf(fetchMock);
    expect(call.url).toContain('/api/v1/projects/7/window/preview');
    expect(call.method).toBe('POST');
    expect(call.body).toEqual({ offsetDays: null });
  });

  it('changeProjectWindow: PUT …/window зі зміщенням і причиною', async () => {
    const fetchMock = stubFetch();

    await changeProjectWindow(7, 30, 'Лист №5');

    const call = callOf(fetchMock);
    expect(call.url).toMatch(/\/api\/v1\/projects\/7\/window$/);
    expect(call.method).toBe('PUT');
    expect(call.body).toEqual({ offsetDays: 30, reason: 'Лист №5' });
  });

  it('setProjectTemplateRule: PUT …/templates/{projectTemplateId}/rule з правилом', async () => {
    const fetchMock = stubFetch();

    await setProjectTemplateRule(7, 12, {
      ruleKind: 'Monthly',
      periodPolicyId: 3,
      windowOffsetDays: 10,
      yearEndAutoReopen: false,
    });

    const call = callOf(fetchMock);
    expect(call.url).toContain('/api/v1/projects/7/templates/12/rule');
    expect(call.method).toBe('PUT');
    expect(call.body).toEqual({ ruleKind: 'Monthly', periodPolicyId: 3, windowOffsetDays: 10, yearEndAutoReopen: false });
  });

  it('setProjectOwner: PUT …/owner; null знімає власника', async () => {
    const fetchMock = stubFetch();

    await setProjectOwner(7, null);

    const call = callOf(fetchMock);
    expect(call.url).toContain('/api/v1/projects/7/owner');
    expect(call.method).toBe('PUT');
    expect(call.body).toEqual({ userId: null });
  });

  it('системне типове: GET, POST …/preview і PUT на /settings/project-window', async () => {
    let fetchMock = stubFetch();
    await fetchProjectWindowSettings();
    expect(callOf(fetchMock)).toMatchObject({ method: 'GET' });
    expect(callOf(fetchMock).url).toMatch(/\/api\/v1\/settings\/project-window$/);

    fetchMock = stubFetch();
    await previewProjectWindowSettings({ offsetDays: 60 });
    expect(callOf(fetchMock).url).toContain('/api/v1/settings/project-window/preview');
    expect(callOf(fetchMock)).toMatchObject({ method: 'POST', body: { offsetDays: 60 } });

    fetchMock = stubFetch();
    await saveProjectWindowSettings({ offsetDays: 60, yearEndAutoReopen: false, reason: 'Наказ 7' });
    expect(callOf(fetchMock).url).toMatch(/\/api\/v1\/settings\/project-window$/);
    expect(callOf(fetchMock)).toMatchObject({
      method: 'PUT',
      body: { offsetDays: 60, yearEndAutoReopen: false, reason: 'Наказ 7' },
    });
  });
});
