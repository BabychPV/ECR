import type { JSX, ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import {
  cancelAutosave,
  registerSliceSaver,
  registerUnloadFlush,
  scheduleAutosave,
  useDocumentPending,
} from '../autosave';
import { markPendingRejected, putPendingEdit, resetPending } from '../pendingStore';
import type { PendingEdit } from '../useCellPatch';

/**
 * AN-39 / L8-08: held (server-rejected) edits do not go by beacon, so closing
 * the tab lost them silently. Now they get the browser's native question; the rest - as before.
 */

const edit: PendingEdit = { rowKey: 'r1', columnCode: 'C1', value: 'abc', isEmpty: false, baseVersion: 'v1' };
const other: PendingEdit = { rowKey: 'r2', columnCode: 'C1', value: 5, isEmpty: false, baseVersion: 'v1' };

function wrapper({ children }: { children: ReactNode }): JSX.Element {
  return <QueryClientProvider client={new QueryClient()}>{children}</QueryClientProvider>;
}

function unloadEvent(): Event {
  return new Event('beforeunload', { cancelable: true });
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('L8-08: beforeunload і утримані правки', () => {
  it('flush повертає true -> preventDefault (рідне питання браузера)', () => {
    const event = unloadEvent();
    const off = registerUnloadFlush(() => true, () => true);
    window.dispatchEvent(event);
    off();

    expect(event.defaultPrevented).toBe(true);
  });

  it('утримана правка в сховищі: закриття вкладки питає; маячка немає, правильні правки зберігає звичайний шлях після обробника', () => {
    vi.useFakeTimers();
    const fetchMock = vi.fn(() => Promise.resolve(new Response('{}')));
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });
    const saved: unknown[] = [];
    const off = registerSliceSaver(4, 202609, (edits) => saved.push(...edits));

    putPendingEdit(4, 202609, edit);
    putPendingEdit(4, 202609, other);
    markPendingRejected(4, 202609, [{ edit, message: 'bad', scope: 'cell' }]);

    const event = unloadEvent();
    window.dispatchEvent(event);

    expect(event.defaultPrevented).toBe(true);
    // ⛔ L8-08: "Stay" must not leave edits with an old baseVersion after the beacon.
    expect(fetchMock).not.toHaveBeenCalled();
    expect(saved).toHaveLength(0);

    vi.runAllTimers();

    expect(saved).toEqual([other]);
    expect(fetchMock).not.toHaveBeenCalled();
    off();
    vi.useRealTimers();
  });

  it('лише правильні правки: діалогу немає (поведінка D-134 збережена)', () => {
    const fetchMock = vi.fn(() => Promise.resolve(new Response('{}')));
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(4, 202609, other);

    const event = unloadEvent();
    window.dispatchEvent(event);

    expect(event.defaultPrevented).toBe(false);
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('жодних правок: діалогу немає й нічого не надсилається', () => {
    const fetchMock = vi.fn(() => Promise.resolve(new Response('{}')));
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });

    const event = unloadEvent();
    window.dispatchEvent(event);

    expect(event.defaultPrevented).toBe(false);
    expect(fetchMock).not.toHaveBeenCalled();
  });
});

/**
 * AN-104 / `D1-03`: closing the tab while a save is still IN FLIGHT.
 *
 * ⛔ The beacon would carry the whole slice - including the cell whose PATCH is already flying, with the old cache version.
 * If the first request managed to commit, the beacon got `409` and ("all or
 * nothing") took the newer edit B with it - silently.
 */
describe('AN-104 / D1-03: beforeunload під час збереження в дорозі', () => {
  it('PATCH у дорозі: маячка немає, натомість рідне питання браузера', () => {
    vi.useFakeTimers();
    // The first PATCH (ownerless slice) never answers - it is "in flight".
    const fetchMock = vi.fn((..._args: unknown[]) => new Promise<Response>(() => {}));
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });

    putPendingEdit(4, 202609, edit);
    scheduleAutosave();
    vi.runOnlyPendingTimers();
    const sentBefore = fetchMock.mock.calls.length;

    // Edit B - after A was sent, before the tab closes.
    putPendingEdit(4, 202609, other);

    const event = unloadEvent();
    window.dispatchEvent(event);

    // ⛔ Mutation: remove `hasInFlight()` in the handler - the beacon (`keepalive`) goes
    // with A@old version and B, and `defaultPrevented` stays `false`.
    expect(event.defaultPrevented).toBe(true);
    const beacons = fetchMock.mock.calls.filter(
      (call) => (call[1] as RequestInit | undefined)?.keepalive === true,
    );
    expect(beacons).toHaveLength(0);
    expect(fetchMock.mock.calls.length).toBe(sentBefore);

    vi.useRealTimers();
  });
});

/**
 * F6-05: dirty document header + unsaved grid edit. The header asks "Leave the page?", while
 * the grid beacon went BEFORE the answer: "Stay" left the edit in the store with an old cache version -
 * the next save got `409` on its own edits.
 */
describe('F6-05: beforeunload із незбереженим в іншому джерелі', () => {
  it('брудна шапка + правка сітки: питання браузера, маячка немає, звичайне збереження після обробника', () => {
    vi.useFakeTimers();
    const fetchMock = vi.fn((..._args: unknown[]) => Promise.resolve(new Response('{}')));
    vi.stubGlobal('fetch', fetchMock);
    renderHook(() => useDocumentPending(1), { wrapper });
    const saved: unknown[] = [];
    const offSaver = registerSliceSaver(4, 202609, (edits) => saved.push(...edits));
    const offHeader = registerUnsavedSource('header', { hasUnsaved: () => true });

    putPendingEdit(4, 202609, other);

    const event = unloadEvent();
    window.dispatchEvent(event);

    // ⛔ Mutation: remove `otherUnsaved` in the handler - the beacon (`keepalive`) goes, `defaultPrevented` stays `false`.
    expect(event.defaultPrevented).toBe(true);
    expect(fetchMock).not.toHaveBeenCalled();
    expect(saved).toHaveLength(0);

    vi.runAllTimers();

    expect(saved).toEqual([other]);
    expect(fetchMock).not.toHaveBeenCalled();
    offHeader();
    offSaver();
    vi.useRealTimers();
  });
});
