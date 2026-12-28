import { claimPartFailure } from '@/shared/ui/partFailures';
/**
 * Monaco loading for the script editor: ONE per tab session (✎ P-1124-1, measured 25.11).
 *
 * ⛔ Previously `ScriptEditor` loaded two chunks SEQUENTIALLY (`expressions/monaco`, then `editor.api`) and only after
 * mounting: a waterfall on first open. Now both go in parallel, and the methodology versions page
 * (from which the person goes to the editor) warms them up in the browser's idle time (`requestIdleCallback`).
 */
type Loaded = readonly [typeof import('../expressions/monaco'), typeof import('monaco-editor/editor/editor.api')];

let pending: Promise<Loaded> | null = null;

/** Monaco and theme chunks; a repeated call returns the same request. A failure resets the cache; the next call retries. */
export function loadScriptEditorModules(): Promise<Loaded> {
  pending ??= Promise.all([import('../expressions/monaco'), import('monaco-editor/editor/editor.api')]).catch(
    (error: unknown) => {
      pending = null;
      throw error;
    },
  );

  return pending;
}

/**
 * Warm-up in browser idle time. Without `requestIdleCallback` (jsdom, old engines) it does nothing: warm-up must not
 * compete with the page's first frame, and the editor will load itself anyway.
 */
export function preloadScriptEditorWhenIdle(): () => void {
  if (typeof window === 'undefined' || typeof window.requestIdleCallback !== 'function') return () => undefined;

  const handle = window.requestIdleCallback(() => {
    void loadScriptEditorModules().catch(claimPartFailure);
  });

  return () => window.cancelIdleCallback(handle);
}
