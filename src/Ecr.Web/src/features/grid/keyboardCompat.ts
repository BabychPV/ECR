/**
 * Enter key compatibility for keyboards without the modern `KeyboardEvent.key`
 * (Q-30x, Critical).
 *
 * ⛔ Root of the defect (Stage 1, proven with live RevoGrid in a browser): RevoGrid's built-in
 * text editor recognizes Enter ONLY by strict comparison
 * `event.key === 'Enter'` (`@revolist/revogrid`, `TextEditor.onKeyDown` →
 * `key.utils.isEnterKeyValue`) - with no fallback to the legacy
 * numeric `keyCode`/`which`. Input sources that do not populate the modern
 * `.key` (keyboard emulators of barcode scanners and data collection terminals
 * outside a standard keyboard, some keyboard proxies in RDP/Citrix sessions,
 * old IME layers) traditionally send ONLY the key code (`keyCode === 13`)
 * - and for such an Enter press NOTHING happens in RevoGrid: neither
 * cell save nor a move to the next row. The cell stays in
 * edit mode, which looks like ordinary unfinished input, until the
 * cell is left by ANOTHER path (Tab, click) - and without that the input is silently
 * lost. Tab in RevoGrid is checked the same way (`event.key ===
 * 'Tab'`), but remains reliable almost always: browsers and keyboard drivers
 * do not sacrifice `.key` specifically for Tab, because standard focus navigation
 * depends on it.
 *
 * ⚠ The fix is NOT our own save path bypassing RevoGrid: a second copy of the
 * commit logic would diverge from the library's on the first change of its
 * behavior. Instead the listener is installed on the CONTAINER with `capture: true`
 * - i.e. it fires BEFORE the bubble handler that RevoGrid attaches directly to
 * the editor `<input>` (the capture phase always precedes the "at target" phase) - and
 * ADDS `key` if the event source did not populate it but left a
 * recognizable legacy code. After that RevoGrid sees a normal Enter and goes
 * its usual, already verified way - with no duplication of save logic.
 */

/** Minimal `KeyboardEvent` intersection needed for recognition. */
interface EnterLikeKeyEvent {
  readonly key: string;
  readonly keyCode?: number;
  readonly which?: number;
}

/** Enter/Return key code in the legacy (but still ubiquitous) `keyCode`/`which`. */
const LEGACY_ENTER_CODE = 13;

/**
 * Whether the event should be treated as Enter even if the modern `key` is empty.
 *
 * ⚠ If `key` is populated and is NOT `'Enter'` - the event is deliberately not Enter (we
 * do not substitute, for example, `'Tab'` or a letter). The legacy code is considered only
 * when the modern field is absent altogether.
 */
export function isEnterKeyEvent(event: EnterLikeKeyEvent): boolean {
  if (event.key === 'Enter') return true;
  if (event.key.length > 0) return false;

  return event.keyCode === LEGACY_ENTER_CODE || event.which === LEGACY_ENTER_CODE;
}

/**
 * Installs Enter normalization on the grid container (capture phase).
 *
 * @returns Unsubscribe function - removes the listener on teardown.
 */
export function installEnterKeyCompat(container: HTMLElement): () => void {
  const handler = (event: KeyboardEvent): void => {
    if (event.key !== 'Enter' && isEnterKeyEvent(event)) {
      // ⚠ `key` on `KeyboardEvent.prototype` is only a getter: an own property of
      // the instance shadows it for ANY subsequent read of this same
      // event, including the RevoGrid handler downstream (the same event
      // object as here).
      Object.defineProperty(event, 'key', { value: 'Enter', configurable: true });
    }
  };

  container.addEventListener('keydown', handler, true);

  return () => container.removeEventListener('keydown', handler, true);
}
