import { Suspense, useCallback, useState, type ReactNode } from 'react';
import type { LegacyScope } from './legacyConversionModel';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// ⚠ Separate chunk: the source entity page and the builder's «PI» tab do not carry the dialog until it is opened.
const LegacyConvertModal = lazyPart(async () => ({ default: (await import('./LegacyConvertModal')).LegacyConvertModal }), DialogNotLoaded);

export interface LegacyConvertTarget {
  /** Conversion bounds. */
  readonly scope: LegacyScope;
  /** Wider bounds to choose from (for a table — the whole template version). */
  readonly wider?: LegacyScope | null;
}

export interface LegacyConvertModalHandle {
  /** Opens «Convert to binding» for the bounds. */
  readonly open: (target: LegacyConvertTarget) => void;
  /** Dialog node — place it anywhere in the tree of whoever opens it. */
  readonly modal: ReactNode;
}

/** ✎ D-603 step 10: entry point of «Convert to binding…» — the source entity page and the «PI» tab of the template table. */
export function useLegacyConvertModal(onDone?: () => void): LegacyConvertModalHandle {
  const [state, setState] = useState<{ readonly target: LegacyConvertTarget; readonly seq: number } | null>(null);
  // Each opening is a fresh dialog state (a new dry run, no marks from the previous one).
  const open = useCallback(
    (target: LegacyConvertTarget) => setState((prev) => ({ target, seq: (prev?.seq ?? 0) + 1 })),
    [],
  );

  const modal =
    state === null ? null : (
      <Suspense fallback={null}>
        <LegacyConvertModal
          key={state.seq}
          scope={state.target.scope}
          wider={state.target.wider ?? null}
          opened
          onClose={() => setState(null)}
          onDone={onDone}
        />
      </Suspense>
    );

  return { open, modal };
}
