/**
 * F430: Esc closes an open menu also while the focus is still on its button, in every menu of the application.
 *
 * Mantine hears the key only inside the dropdown, and the focus gets there a moment after the menu opened (or not at all, when the
 * button keeps it). On `window` in the capture phase, before a drawer or a full screen around the menu takes the same key for itself:
 * one Esc closes one thing. The button is pressed the way a person would do it, so a menu whose state the screen holds closes as well.
 */
function onEscape(event: KeyboardEvent): void {
  if (event.key !== 'Escape' || event.isComposing || event.defaultPrevented || !(event.target instanceof Element)) return;

  const button = event.target.closest<HTMLElement>('[aria-haspopup="menu"][aria-expanded="true"]');
  if (button === null) return;

  event.preventDefault();
  event.stopImmediatePropagation();
  button.click();
}

/** Called once, before the first render: of the listeners on `window` the earlier one is asked first. Returns the removal. */
export function closeMenusOnEscape(): () => void {
  window.addEventListener('keydown', onEscape, true);

  return () => window.removeEventListener('keydown', onEscape, true);
}
