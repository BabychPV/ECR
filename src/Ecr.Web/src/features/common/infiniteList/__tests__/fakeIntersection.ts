import { act } from '@testing-library/react';
import { vi } from 'vitest';

/**
 * A controllable `IntersectionObserver` stand-in for infinite scroll tests (W-3).
 *
 * `observe()` via `queueMicrotask` reports the CURRENT `visible` state — like a browser that immediately gives a new
 * observer the current intersection; `setVisible(v)` notifies all live ones; `disconnect()` removes from the list.
 */
export interface IntersectionProbe {
  readonly setVisible: (visible: boolean) => void;
  /** Number of live (not disconnected) observers. */
  readonly live: () => number;
}

interface Entry {
  target: Element | null;
  readonly callback: IntersectionObserverCallback;
  readonly self: IntersectionObserver;
}

export function installIntersection(initiallyVisible: boolean): IntersectionProbe {
  let visible = initiallyVisible;
  const live = new Set<Entry>();

  class FakeObserver {
    private readonly entry: Entry;

    constructor(callback: IntersectionObserverCallback) {
      this.entry = { target: null, callback, self: this as unknown as IntersectionObserver };
      live.add(this.entry);
    }

    observe(target: Element): void {
      const entry = this.entry;
      entry.target = target;
      queueMicrotask(() => {
        if (!live.has(entry) || entry.target === null) return;
        entry.callback([{ target, isIntersecting: visible } as unknown as IntersectionObserverEntry], entry.self);
      });
    }

    unobserve(): void {
      this.entry.target = null;
    }

    disconnect(): void {
      live.delete(this.entry);
    }

    takeRecords(): IntersectionObserverEntry[] {
      return [];
    }
  }

  vi.stubGlobal('IntersectionObserver', FakeObserver);

  return {
    setVisible: (next) => {
      visible = next;
      act(() => {
        for (const entry of [...live]) {
          if (entry.target === null) continue;
          entry.callback(
            [{ target: entry.target, isIntersecting: next } as unknown as IntersectionObserverEntry],
            entry.self,
          );
        }
      });
    },
    live: () => live.size,
  };
}
