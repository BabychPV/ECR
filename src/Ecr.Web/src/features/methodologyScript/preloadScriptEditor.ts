import { loadOnce } from '@/shared/ui/loadOnce';
import { preloadPart } from '@/shared/ui/partFailures';
/**
 * Monaco loading for the script editor: ONE per tab session (✎ P-1124-1, measured 25.11).
 *
 * ⛔ Previously `ScriptEditor` loaded two chunks SEQUENTIALLY (`expressions/monaco`, then `editor.api`) and only after
 * mounting: a waterfall on first open. Now both go in parallel, and the methodology versions page
 * (from which the person goes to the editor) warms them up in the browser's idle time (`requestIdleCallback`).
 */
type Loaded = readonly [typeof import('../expressions/monaco'), typeof import('monaco-editor/editor/editor.api')];

const modules = loadOnce<Loaded>(() => Promise.all([import('../expressions/monaco'), import('monaco-editor/editor/editor.api')]));

/** Monaco and theme chunks; a repeated call returns the same request. A failure resets the cache; the next call retries. */
export function loadScriptEditorModules(): Promise<Loaded> {
  return modules.load();
}

/**
 * Warm-up in browser idle time. Without `requestIdleCallback` (jsdom, old engines) it does nothing: warm-up must not
 * compete with the page's first frame, and the editor will load itself anyway.
 */
export function preloadScriptEditorWhenIdle(): () => void {
  if (typeof window === 'undefined' || typeof window.requestIdleCallback !== 'function') return () => undefined;

  const handle = window.requestIdleCallback(() => {
    preloadPart(loadScriptEditorModules);
  });

  return () => window.cancelIdleCallback(handle);
}
