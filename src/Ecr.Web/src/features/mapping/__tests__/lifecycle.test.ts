import { afterEach, describe, expect, it, vi } from 'vitest';
import { EcrApiError } from '@/api/client';
import {
  acceptSourceUnitChange,
  collectedPointsBlockingDelete,
  deleteEntityFieldMap,
  MappingHasCollectedDataKey,
  MappingStateConflictCode,
  pauseEntityFieldMap,
  resumeEntityFieldMap,
} from '@/features/mapping/api';

/**
 * Actions on a mapping (`BE-27`): pause / resume, accepting a unit change,
 * deletion.
 *
 * ⛔ The ADDRESS, METHOD and BODY of every call are checked. A hook that went to the
 * right address with the wrong method gets `405` on the server — and no
 * server test sees this, because it goes to its own route itself.
 */

/** Recorded `fetch` calls, in the order sent. */
const sent: { url: string; method: string; body: unknown }[] = [];

function mockServer(status = 200): void {
  sent.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init?: RequestInit) => {
      sent.push({
        url: String(url),
        method: String(init?.method ?? 'GET'),
        body: init?.body === undefined ? null : JSON.parse(String(init.body)),
      });

      if (status === 204) {
        return new Response(null, { status: 204 });
      }

      return new Response(JSON.stringify({ id: 7, isActive: false }), {
        status,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Дії над мапінгом', () => {
  it('пауза й відновлення — різні адреси одного мапінга, обидві POST', async () => {
    mockServer();

    await pauseEntityFieldMap(7);
    await resumeEntityFieldMap(7);

    expect(sent.map((c) => `${c.method} ${c.url}`)).toEqual([
      'POST /api/v1/entity-field-maps/7/pause',
      'POST /api/v1/entity-field-maps/7/resume',
    ]);
  });

  it('приймання зміни одиниці йде з ПОРОЖНІМ тілом — сервер бере одиницю з позначки', async () => {
    // ⛔ Body `{}`, WITHOUT `sourceUnitId`: the contract (`ФВ-16.9`) leaves the decision
    // "which unit to accept" to the server, not the client — the server knows which
    // unit the collection has just seen (`pendingSourceUnitChange.actualUnitId`).
    mockServer();

    await acceptSourceUnitChange(7);

    expect(sent).toEqual([
      {
        url: '/api/v1/entity-field-maps/7/accept-unit-change',
        method: 'POST',
        body: {},
      },
    ]);
  });

  it('видалення йде методом DELETE і без тіла', async () => {
    mockServer(204);

    await deleteEntityFieldMap(7);

    expect(sent).toEqual([{ url: '/api/v1/entity-field-maps/7', method: 'DELETE', body: null }]);
  });
});

describe('Відмова «за мапінгом уже зібрано дані»', () => {
  function conflict(messageKey: string, collectedPoints?: number): EcrApiError {
    return new EcrApiError({
      title: 'conflict',
      status: 409,
      errorCode: MappingStateConflictCode,
      correlationId: 'cid',
      extensions2: { messageKey, ...(collectedPoints === undefined ? {} : { collectedPoints }) },
    });
  }

  it('віддає число точок — діалог має що показати замість «повторити»', () => {
    expect(collectedPointsBlockingDelete(conflict(MappingHasCollectedDataKey, 4812))).toBe(4812);
  });

  it('інший стан того самого коду не читається як «є дані»', () => {
    // ⛔ `ECR-INT-0409` covers four states. If the code itself distinguished them,
    // the client would offer a pause in response to "already paused" — i.e.
    // advise doing what is already done.
    expect(collectedPointsBlockingDelete(conflict('err.ECR-INT-0409.mappingAlreadyPaused', 4812)))
      .toBeNull();
  });

  it('відмова без числа не видає себе за відповідь', () => {
    // ⚠ `null`, not `0`. Zero would mean "no data", i.e. it would explain
    // a failure that does not occur under this condition.
    expect(collectedPointsBlockingDelete(conflict(MappingHasCollectedDataKey))).toBeNull();
    expect(collectedPointsBlockingDelete(new Error('boom'))).toBeNull();
  });
});
