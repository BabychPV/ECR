import type { KeyboardEvent } from 'react';

/**
 * `Enter` у полі діалогу = основна дія (G1, тестер 06.12: B-01…B-06 — «Enter не сабмітить» у діалогах нової
 * версії, аркуша, рядка, користувача, каналу).
 *
 * Основна дія — кнопка з `data-dialog-primary`, а без позначки — ЄДИНА заповнена (`filled`, без `variant` або
 * `variant="filled"`) кнопка діалогу (кілька без позначки — неоднозначно, `Enter` нічого не натискає). Працює в оболонках `FormModal` і `ResizableModal` (а через них — у `ConfirmModal`,
 * `ReasonModal`, `Wizard` і діалогах, що перейшли на `FormModal`).
 *
 * ⛔ Коли `Enter` НЕ натискає нічого:
 * - не з текстового поля (кнопка, посилання, прапорець) — там `Enter` робить своє рідне;
 * - `textarea` і редактор (`contenteditable`) — там `Enter` переносить рядок; `Ctrl+Enter` із `textarea` — дія;
 * - поле-список (`role="combobox"`, `aria-haspopup`): `Enter` вибирає пункт списку, а не зберігає форму;
 * - подію вже взяв хтось інший (`defaultPrevented`), набір IME, модифікатори;
 * - основна кнопка вимкнена або зайнята (`data-loading`) — вимкнена кнопка не обіцяє дії;
 * - небезпечна дія (колір `statusError`) без явної позначки: `ConfirmModal` тримає фокус на «Cancel» (`L6`), і
 *   `Enter` у полі «введіть назву» не має видаляти за людину.
 */
const NotFilled = new Set(['default', 'subtle', 'light', 'outline', 'transparent', 'white']);

function isDanger(button: HTMLElement): boolean {
  return (button.getAttribute('style') ?? '').includes('statusError');
}

function usable(button: HTMLButtonElement): boolean {
  return !button.disabled && button.getAttribute('data-disabled') !== 'true' && !button.hasAttribute('data-loading');
}

/**
 * Основна кнопка діалогу `root` або `null`, якщо її немає чи вона зараз нічого не зробить.
 *
 * ✎ fx-dialogs-lows (AC-1): явна позначка `data-dialog-primary` важить найбільше; БЕЗ позначки основною є лише ЄДИНА
 * заповнена кнопка діалогу — не «остання з кількох» (вгадування тихо натискало «Add another» замість «Save»). Кілька
 * заповнених без позначки — неоднозначно, `Enter` нічого не натискає: розробник ставить `data-dialog-primary`.
 * Небезпечна (`statusError`) — ніколи, навіть позначена.
 */
export function dialogPrimary(root: ParentNode): HTMLButtonElement | null {
  const marked = root.querySelectorAll<HTMLButtonElement>('button[data-dialog-primary]');
  const explicit = marked.item(marked.length - 1) as HTMLButtonElement | null;
  if (explicit !== null) return usable(explicit) && !isDanger(explicit) ? explicit : null;

  const candidates = Array.from(root.querySelectorAll<HTMLButtonElement>('button.mantine-Button-root')).filter(
    (button) => !NotFilled.has(button.getAttribute('data-variant') ?? 'filled') && button.closest('[data-dialog-no-enter]') === null,
  );
  const only = candidates.length === 1 ? candidates[0] : undefined;
  if (only === undefined || isDanger(only)) return null;

  return usable(only) ? only : null;
}

/** Чи `Enter` із цього вузла — «зберегти форму», а не рідна дія самого вузла. */
export function isSubmitEnter(event: Pick<KeyboardEvent, 'key' | 'shiftKey' | 'altKey' | 'metaKey' | 'ctrlKey' | 'defaultPrevented' | 'target'> & {
  readonly nativeEvent?: { readonly isComposing?: boolean };
}): boolean {
  if (event.key !== 'Enter' || event.defaultPrevented || event.shiftKey || event.altKey || event.metaKey) return false;
  if (event.nativeEvent?.isComposing === true) return false;

  const target = event.target as HTMLElement | null;
  if (target === null || typeof target.tagName !== 'string') return false;
  if (target.closest('[data-dialog-no-enter]') !== null) return false;

  if (target.tagName === 'TEXTAREA') return event.ctrlKey;
  if (event.ctrlKey || target.tagName !== 'INPUT') return false;

  const input = target as HTMLInputElement;
  if (['button', 'submit', 'reset', 'checkbox', 'radio', 'file', 'range', 'color'].includes(input.type)) return false;
  if (input.getAttribute('role') === 'combobox' || input.hasAttribute('aria-haspopup')) return false;

  return true;
}

/**
 * Обробник `keydown` діалогу: `Enter` у полі натискає основну кнопку.
 *
 * ⚠ Після натиску — `preventDefault()`: зовнішній обробник (корінь `Modal` оболонки) бачить подію вже взятою й не
 * натискає вдруге.
 */
export function submitOnEnter(event: KeyboardEvent<HTMLElement>): void {
  if (!isSubmitEnter(event)) return;

  const scope = (event.target as HTMLElement).closest('[role="dialog"]') ?? event.currentTarget;
  const primary = dialogPrimary(scope);
  if (primary === null) return;

  event.preventDefault();
  primary.click();
}
