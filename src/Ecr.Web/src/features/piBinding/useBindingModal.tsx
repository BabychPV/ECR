import { Suspense, useCallback, useState, type ReactNode } from 'react';
import type { BindingTarget } from './bindingModel';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// ⚠ Separate chunk: neither the table builder nor (later) the document grid carries the dialog until it is opened.
// Budget: the grid chunk is already at the 185 KB ceiling — only `lazy` here, no static import of the dialog.
const BindingModal = lazyPart(async () => ({ default: (await import('./BindingModal')).BindingModal }), DialogNotLoaded);

export interface BindingModalHandle {
  /** Opens «Bind to PI…» for a row/cell or edits an existing binding. */
  readonly open: (target: BindingTarget) => void;
  /** Dialog node — place it anywhere in the tree of whoever opens it. */
  readonly modal: ReactNode;
}

export interface BindingModalOptions {
  /** A binding was created, changed or removed (the document grid rereads the slice so that the «PI» mark appears). */
  readonly onSaved?: () => void;
}

/**
 * ✎ D-603 step 8: entry point of «Bind to PI…» — the table builder and the document grid (the grid panel button for
 * a selected monthly cell: `open({ tableDefId, rowKey, columnDefId, monthColumns })`).
 */
export function useBindingModal(options: BindingModalOptions = {}): BindingModalHandle {
  const { onSaved } = options;
  const [state, setState] = useState<{ readonly target: BindingTarget; readonly seq: number } | null>(null);
  // Each opening is a fresh dialog state (another cell does not inherit the previous form).
  const open = useCallback((target: BindingTarget) => setState((prev) => ({ target, seq: (prev?.seq ?? 0) + 1 })), []);

  const modal =
    state === null ? null : (
      <Suspense fallback={null}>
        <BindingModal key={state.seq} target={state.target} opened onClose={() => setState(null)} onSaved={onSaved} />
      </Suspense>
    );

  return { open, modal };
}
