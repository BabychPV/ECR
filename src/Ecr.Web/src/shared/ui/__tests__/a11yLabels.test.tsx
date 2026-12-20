import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider, Modal, PasswordInput } from '@mantine/core';

/**
 * `X-26`: accessible names of utility buttons were English LITERALS in
 * a catalog bypass — the Russian and Kazakh UI announced «Close
 * notification» and «Toggle password visibility» in English.
 *
 * ⚠ The catalog is really loaded here: without it, telling «from the catalog»
 * from «fallback literal» is impossible.
 */

type Fresh = {
  loadCatalog: typeof import('@/shared/i18n').loadCatalog;
  theme: typeof import('@/shared/theme/theme').theme;
  labels: typeof import('@/shared/ui/a11yLabels');
};

/**
 * ⛔ The i18n catalog lives in module state and is not reset: a test that loaded ru
 * would break «before the catalog» in a different order (--sequence.shuffle). So every test
 * takes FRESH copies of the modules after vi.resetModules().
 */
let fresh: Fresh;

beforeEach(async () => {
  vi.resetModules();
  const [i18n, themeModule, labels] = await Promise.all([
    import('@/shared/i18n'),
    import('@/shared/theme/theme'),
    import('@/shared/ui/a11yLabels'),
  ]);
  fresh = { loadCatalog: i18n.loadCatalog, theme: themeModule.theme, labels };
});

function catalog(strings: Record<string, string>): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify({ languageCode: 'ru', revision: 2, strings }), {
          status: 200,
          headers: { 'Content-Type': 'application/json', ETag: '"public-ru-2"' },
        }),
      ),
    ),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  localStorage.clear();
});

describe('a11yLabels: доступні імена — з каталогу', () => {
  it('до каталогу — англійський запасний, а не ⟦ключ⟧', () => {
    expect(fresh.labels.closeNotificationLabel()).toBe('Close notification');
    expect(fresh.labels.undoLabel()).toBe('Undo');
    expect(fresh.labels.passwordToggleProps()).toEqual({ 'aria-label': 'Toggle password visibility', tabIndex: 0 });
  });

  it('з каталогом — текст каталогу, і геттер читає його в момент звернення', async () => {
    // The object is taken BEFORE the catalog loads — this is how the theme and toasts import it.
    const props = fresh.labels.closeNotificationButtonProps;

    catalog({
      'common.closeNotification': 'Закрыть уведомление',
      'common.togglePasswordVisibility': 'Показать или скрыть пароль',
      'common.undo': 'Отменить',
    });
    await fresh.loadCatalog('ru', 'public');

    // ⛔ The mutation «return the literal» (old behaviour) gives English here.
    expect({ ...props }).toEqual({ 'aria-label': 'Закрыть уведомление' });
    expect(fresh.labels.undoLabel()).toBe('Отменить');

    render(
      <MantineProvider>
        <PasswordInput label="Password" visibilityToggleButtonProps={fresh.labels.passwordToggleProps()} />
      </MantineProvider>,
    );

    expect(screen.getByRole('button', { name: 'Показать или скрыть пароль' })).toBeTruthy();
  });

  // P3-N6: the modal's close cross in ru is the Russian «Close», not the theme's English literal. Mutation (manual, restored): return
  // `closeButtonProps: { 'aria-label': 'Close' }` in `theme.ts` - the test is red.
  it('хрестик модалки: до каталогу - Close, з каталогом ru - Закрыть', async () => {
    const open = (): void => {
      render(
        <MantineProvider theme={fresh.theme}>
          <Modal opened onClose={() => undefined} title="Title" transitionProps={{ duration: 0 }}>
            body
          </Modal>
        </MantineProvider>,
      );
    };
    open();
    expect(screen.getByRole('button', { name: 'Close' })).toBeTruthy();
    cleanup();

    catalog({ 'common.close': 'Закрыть' });
    await fresh.loadCatalog('ru', 'public');
    open();

    expect(screen.getByRole('button', { name: 'Закрыть' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Close' })).toBeNull();
  });
});
