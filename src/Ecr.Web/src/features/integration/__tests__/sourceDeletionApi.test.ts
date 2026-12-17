import { beforeEach, describe, expect, it, vi } from 'vitest';

const apiFetch = vi.fn<(path: string, init?: RequestInit) => Promise<unknown>>();
vi.mock('@/api/client', () => ({ apiFetch: (path: string, init?: RequestInit) => apiFetch(path, init) }));

import {
  deleteSourceObject,
  fetchDeleteImpact,
  listSourceDeletions,
  restoreSourceObject,
  type SourceDeletionKind,
} from '../sourceDeletionApi';

const kinds: readonly SourceDeletionKind[] = ['DataSource', 'SourceEntity', 'CalcSubject'];

describe('features/integration/sourceDeletionApi (integ-source-delete-cascade)', () => {
  beforeEach(() => {
    apiFetch.mockReset();
    apiFetch.mockResolvedValue(undefined);
  });

  it('кожен вид об’єкта ходить своєю адресою: перегляд GET, видалення DELETE, відновлення POST', async () => {
    for (const kind of kinds) {
      await fetchDeleteImpact(kind, 7);
      await deleteSourceObject(kind, 7, 'v1', { confirmName: 'X', reason: 'r', impactHash: 'h' });
      await restoreSourceObject(kind, 7);
    }
    await listSourceDeletions();

    expect(apiFetch.mock.calls.map(([path, init]) => `${init?.method ?? 'GET'} ${path}`)).toEqual([
      'GET /api/v1/data-sources/7/delete-impact',
      'DELETE /api/v1/data-sources/7',
      'POST /api/v1/data-sources/7/restore',
      'GET /api/v1/sources/7/delete-impact',
      'DELETE /api/v1/sources/7',
      'POST /api/v1/sources/7/restore',
      'GET /api/v1/calc-subjects/7/delete-impact',
      'DELETE /api/v1/calc-subjects/7',
      'POST /api/v1/calc-subjects/7/restore',
      'GET /api/v1/source-deletions',
    ]);
  });

  it('видалення несе If-Match із версією перегляду і тіло з назвою, причиною й хешем наслідків', async () => {
    await deleteSourceObject('SourceEntity', 3, 'abc', { confirmName: 'VIEW_1', reason: 'old view', impactHash: 'f00' });

    const [, init] = apiFetch.mock.calls[0]!;
    expect(new Headers(init?.headers).get('If-Match')).toBe('"abc"');
    expect(JSON.parse(String(init?.body))).toEqual({ confirmName: 'VIEW_1', reason: 'old view', impactHash: 'f00' });
  });
});
