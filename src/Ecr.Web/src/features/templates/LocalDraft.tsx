import { useEffect, useId, useRef, useState, type JSX, type ReactNode } from 'react';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';

/**
 * A dialog draft that lives IN the dialog itself, not on the page.
 *
 * ⛔ The reason is not style but a live defect (2026-09-23): on
 * `TemplateVersionPage` the drafts of all dialogs ("Add sheet", table,
 * column, row, formula, rules…) were page state, and every
 * key press re-rendered the whole page together with the structure
 * tree. On a version with 91 tables and ~3000 columns that is ~195 thousand fibers
 * per character — a stand measurement: median 5.4 s (dev) and 2.0 s (prod build)
 * from key press to frame. Here the typing state is local: only this
 * component and the form under it update; the page knows only "opened/closed"
 * (`initial`) and gets the ready draft in the save handler.
 *
 * ⚠ `initial` is read only on MOUNT — like `useState`.
 * To put a new value into an already open dialog (for example, a just
 * created rule), the page changes `key`, not `initial`.
 *
 * ⚠ Put the lazy editor's OUTER `<Suspense>`, not an inner one: otherwise
 * swapping the placeholder for the form would remount and reset the input.
 *
 * ⚠ UI-36: a changed draft is a source of unsaved changes for `UnsavedGuard`
 * (`unsavedSources.ts`). There is deliberately no `flush`: the form is written only by its button, so
 * leaving the page with an open changed form shows a dialog and does not silently
 * lose the input. "Changed" is any `setDraft` after mounting (forms
 * return a new object on every edit); closing the dialog removes the registration.
 */
export function LocalDraft<T>({
  initial,
  children,
}: {
  initial: T;
  children: (draft: T, setDraft: (next: T) => void) => ReactNode;
}): JSX.Element {
  const [draft, setDraft] = useState<T>(initial);
  // ⚠ A comparison with the MOUNT value: the page may pass `initial` as a new
  // object on every one of its renders (`emptyValidationRuleDraft()`).
  const [start] = useState<T>(initial);
  const dirty = useRef(false);
  dirty.current = draft !== start;
  const id = useId();

  useEffect(() => registerUnsavedSource(`local-draft${id}`, { hasUnsaved: () => dirty.current }), [id]);

  return <>{children(draft, setDraft)}</>;
}
