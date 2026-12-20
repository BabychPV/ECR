import { useEffect, type JSX } from 'react';
import type { BindingTarget } from './bindingModel';
import { useBindingModal } from './useBindingModal';

export interface GridBindingRequest {
  readonly target: BindingTarget;
  /** Press number: each one opens the dialog anew (another cell — a fresh form). */
  readonly seq: number;
}

/**
 * ✎ D-603: «Bind to PI…» from the document grid — the `useBindingModal` host for `DocumentGrid`.
 *
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the grid loads this module `lazy` only after the first press;
 * the grid chunk has neither `useBindingModal` (with the dialog's dependency list for preloading) nor the dialog.
 */
export default function GridBindingHost({
  request,
  onSaved,
}: {
  readonly request: GridBindingRequest;
  readonly onSaved: () => void;
}): JSX.Element | null {
  const binding = useBindingModal({ onSaved });
  const { open } = binding;
  const { target, seq } = request;

  useEffect(() => {
    open(target);
    // `seq` — a new press of the same cell also opens the dialog.
  }, [open, target, seq]);

  return <>{binding.modal}</>;
}
