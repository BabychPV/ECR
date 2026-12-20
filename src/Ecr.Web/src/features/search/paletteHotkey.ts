/**
 * Palette hotkey: `Ctrl+K` / `⌘K`.
 *
 * ⚠ Both `key` and `code` are compared: in a Cyrillic layout (ru, kz) the same
 * key gives `key === 'л'`, while `code` stays `KeyK`.
 */
export function isPaletteHotkey(event: KeyboardEvent): boolean {
  if (!(event.ctrlKey || event.metaKey) || event.altKey || event.shiftKey) return false;

  return event.key.toLowerCase() === 'k' || event.code === 'KeyK';
}

/**
 * Whether the key belongs to someone else.
 *
 * ⛔ In a grid input field (the RevoGrid editor — `<input>`) and in the expression editor
 * (Monaco — `<textarea>`, where `Ctrl+K` opens the chord `Ctrl+K Ctrl+C`)
 * we do NOT intercept the key: otherwise the palette would break their own shortcuts.
 * The same — for any editable field and `contenteditable`, and for an event
 * someone has already handled (`defaultPrevented`).
 */
export function belongsToSomeoneElse(event: KeyboardEvent): boolean {
  if (event.defaultPrevented) return true;

  const target = event.target;
  if (!(target instanceof HTMLElement)) return false;

  if (target.isContentEditable) return true;

  const tag = target.tagName;
  if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return true;

  // Focus is inside the editor or grid on an element without its own input.
  // ⚠ `contenteditable` also as a selector: jsdom has no `isContentEditable`.
  return (
    target.closest('.monaco-editor, revo-grid, [contenteditable=""], [contenteditable="true"]') !==
    null
  );
}
