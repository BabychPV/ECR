import { hasText, t } from '@/shared/i18n';

/**
 * Accessible names of utility buttons - from the catalog, with an English fallback
 * text (`X-26`).
 *
 * ⛔ Until now these were English LITERALS bypassing the catalog («Close notification»,
 * «Toggle password visibility», «Undo»): there were no keys in `09-seed.sql`, and
 * a bare `t()` would have shown the screen reader `⟦key⟧`. So the Russian and Kazakh
 * interface announced these buttons in English.
 *
 * ⚠ The fallback literal stays - and this is not half-heartedness. The toast close button and
 * the password toggle live also BEFORE the catalog is loaded (login page, the toast for
 * the catalog's own failure), and there `⟦…⟧` would be worse than English.
 *
 * ⚠ Functions, not constants: the text is taken at RENDER time, i.e. already in
 * the language the person chose, not the language of the module at import time.
 */

/** Notification close button. */
export function closeNotificationLabel(): string {
  return hasText('common.closeNotification') ? t('common.closeNotification') : 'Close notification';
}

/** Modal close button (`common.close`): the theme used to hold the English literal `Close` and in ru/kz the screen reader announced it in English (P3-N6). */
function closeModalLabel(): string {
  return hasText('common.close') ? t('common.close') : 'Close';
}

/** Getter - as in `closeNotificationButtonProps`: the catalog is read at render time, not at theme import time. */
export const closeModalButtonProps: { readonly 'aria-label': string } = {
  get 'aria-label'(): string {
    return closeModalLabel();
  },
};

/** The "undo" action in the cancel toast. */
export function undoLabel(): string {
  return hasText('common.undo') ? t('common.undo') : 'Undo';
}

/** Password visibility toggle. */
function passwordToggleLabel(): string {
  return hasText('common.togglePasswordVisibility')
    ? t('common.togglePasswordVisibility')
    : 'Toggle password visibility';
}

/**
 * Props of the password visibility toggle (`Q-260`).
 *
 * ⛔ Mantine puts `aria-hidden="true"` and `tabIndex={-1}` on this button by
 * default; the mere presence of the object removes `aria-hidden`, and an explicit
 * `tabIndex: 0` restores the tab stop.
 */
export function passwordToggleProps(): { 'aria-label': string; tabIndex: 0 } {
  return { 'aria-label': passwordToggleLabel(), tabIndex: 0 };
}

/**
 * Props of the notification close button for `notifications.show(...)` and `theme.ts`.
 *
 * ⚠ A getter, not a value: the object stays the same (it is imported by
 * eleven places and the theme), and Mantine spreads it (`{...closeButtonProps}`)
 * during render - which is exactly when the current catalog is read.
 */
export const closeNotificationButtonProps: { readonly 'aria-label': string } = {
  get 'aria-label'(): string {
    return closeNotificationLabel();
  },
};
