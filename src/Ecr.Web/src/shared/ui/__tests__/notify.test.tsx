import { describe, it, expect, afterEach, beforeEach } from 'vitest';
import { act, render, screen, cleanup } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { Notifications, notifications } from '@mantine/notifications';
import { EcrApiError } from '@/api/client';
import { theme } from '@/shared/theme/theme';
import { showApiError, showDone } from '@/shared/ui/notify';

/**
 * UI pass, F8: the close cross on a toast must have an accessible name.
 *
 * ⛔ Why the `accessibility.*.a11y.test.tsx` suite did not see this: `Shell`
 * (`src/test/__tests__/a11yFixtures.tsx`) mounts `MantineProvider`,
 * `QueryClientProvider` and `MemoryRouter` - and no `<Notifications />`.
 * A toast NEVER appears in the scanned tree, so axe does not see its button at
 * all. This is not a weakening of the `button-name` rule, but a limit of the fixture:
 * what is mounted is what is scanned.
 *
 * ⚠ The second half of F8 - the `NumberInput` counter arrows - this file deliberately does not
 * check. Mantine 7.15.2 puts on both arrows
 * `aria-hidden="true"` and `tabIndex={-1}` (`NumberInput.mjs`), i.e. they are already removed
 * from the accessibility tree: a reader does not announce them, and axe rightly
 * skips them. A button outside the accessibility tree does not need a name.
 */
function show(): void {
  render(
    <MantineProvider>
      <Notifications />
    </MantineProvider>,
  );
}

/*
 * ⚠ The notification store is at MODULE level, not component level: without cleanup the toast
 * of the previous test stays in it and the next `getByRole` fails with
 * "found two" - i.e. the test would fail for the wrong reason.
 */
beforeEach(() => {
  notifications.cleanQueue();
  notifications.clean();
});

afterEach(() => {
  cleanup();
});

describe('Сповіщення: кнопка закриття має ім’я', () => {
  it('F8: тост підтвердження — хрестик знаходиться за роллю та іменем', async () => {
    show();

    await act(async () => {
      showDone('Документ подано.');
    });

    // ⛔ The main assertion, and also the mutation proof: remove
    // `closeButtonProps` in `shared/ui/notify.ts` - the button stays on screen,
    // but `getByRole('button', { name })` will no longer find it, because there is no name.
    expect(screen.getByRole('button', { name: 'Close notification' })).toBeDefined();
  });

  it('F8: тост відмови — той самий хрестик, те саме ім’я', async () => {
    show();

    await act(async () => {
      showApiError(
        new EcrApiError({
          title: 'Період закрито',
          detail: 'Період закрито: зміни потребують окремого погодження.',
          status: 409,
          errorCode: 'HTTP-409',
          correlationId: 'cid-notify-1',
        }),
      );
    });

    expect(screen.getByRole('button', { name: 'Close notification' })).toBeDefined();
  });

  it('F8: ім’я не підмінює саме повідомлення — текст відмови лишається видимим', async () => {
    show();

    await act(async () => {
      showDone('Документ подано.');
    });

    // ⚠ A guard against "fixed the name, lost the content": `closeButtonProps`
    // is added ALONGSIDE `message`, not instead of it.
    expect(screen.getByText('Документ подано.')).toBeDefined();
  });

  /**
   * ⛔ The most important assertion of the file, and it is NOT about `shared/ui/notify.ts`.
   *
   * Eleven places call `notifications.show(...)` bypassing the wrapper
   * (`SheetActions.tsx`, `DocumentPage.tsx`, `ExportButton.tsx`,
   * `UserAccessEditor.tsx`, `CreateMappingModal.tsx`, `SourcesPage.tsx`,
   * `PeriodsPage.tsx`, `SnapshotsPage.tsx`, `GrantsPanel.tsx`). A fix
   * only in the wrapper would have closed two calls out of thirteen - and the report "F8 closed"
   * would be untrue for most toasts in the application.
   *
   * So here `notifications.show` is called DIRECTLY, and the provider takes
   * the REAL application theme: it proves that the name comes from `theme.ts`, and
   * not from the wrapper.
   */
  it('F8: тост, показаний повз обгортку, теж має ім’я — воно з теми', async () => {
    render(
      <MantineProvider theme={theme}>
        <Notifications />
      </MantineProvider>,
    );

    await act(async () => {
      notifications.show({ message: 'Розрахунок поставлено в чергу.' });
    });

    // ⛔ Mutation proof: remove `Notification` from `components` in
    // `theme.ts` - this test fails, while the first two stay green.
    expect(screen.getByRole('button', { name: 'Close notification' })).toBeDefined();
  });
});
