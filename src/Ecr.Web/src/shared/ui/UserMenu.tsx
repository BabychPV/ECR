import { useRef, useState, type JSX, type ReactNode } from 'react';
import {
  Button,
  Divider,
  Group,
  Menu,
  Modal,
  SegmentedControl,
  Stack,
  Text,
  useMantineColorScheme,
} from '@mantine/core';
import { useNavigate } from 'react-router-dom';
import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import { apiFetch, beginSignOut, LOGOUT_PATH, recordBeforeSignOut } from '@/api/client';
import { announceSessionChange } from '@/shared/session/sessionChannel';
import { t } from '@/shared/i18n';
import { applyDensity, setDensity, useDensity, type Density } from '@/shared/theme/preferences';
import { LanguageSwitcher } from '@/shared/ui/LanguageSwitcher';
import { TextSizeSwitcher } from '@/shared/ui/TextSizeSwitcher';
import { flushUnsaved, hasUnsavedChanges, UnsavedSettleMs, unsavedCount } from '@/shared/ui/unsavedSources';

/**
 * User profile: theme, language, density, password change, sign-out
 * (`FR-14.14`, `FR-14.15`, `FR-14.9`, `D-131`).
 *
 * ⚠ All toggles are here, not in "Settings": there is no separate settings
 * page in the system, and creating one for a handful of toggles
 * would mean one more menu item that gets opened twice in the whole time of work.
 *
 * ✎ `R-14`: the password change page used to be reachable only via a forced
 * redirect on `mustChangePassword` — a user who wanted to change the password
 * voluntarily had no path to the screen at all. The label is `password.title` (the same
 * key as the page heading): no new catalog string is needed,
 * and the text on the menu item and on the page it opens is the same.
 *
 * ⛔ The path arrives as a PROP (`changePasswordPath`), not from `@/app/routes`
 * directly: `shared/ui` sits BELOW `app` in the allowed import directions
 * (`ClientLayerRulesTests.Client_layers_import_only_downward`), and a direct
 * import of `routes` from here is exactly the violation this guard catches.
 * `AppLayout.tsx` (the `app` layer) passes `routes.changePassword.path`.
 */
export function UserMenu({
  userName,
  changePasswordPath,
  settleTimeoutMs = UnsavedSettleMs,
  items,
}: {
  userName: string;
  changePasswordPath: string;
  /** How long to wait for saving before sign-out (a prop — for tests, as in `UnsavedGuard`). */
  settleTimeoutMs?: number;
  /** More lines of the menu, from the application: this layer does not know the features. */
  items?: ReactNode;
}): JSX.Element {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const { colorScheme, setColorScheme } = useMantineColorScheme();
  // ⚠ A subscription (`shared/theme/preferences.ts`), not a local `useState`:
  // the component itself re-reads density that came from ANYWHERE (a click
  // below, `usePreferenceSync` after the server response, `KitchenSinkPage`).
  // The parent (`AppLayout`) no longer forces a remount via `key` — that hack
  // lost the open state of `Menu` rather than "refreshing" the toggle.
  const rows = useDensity();

  function changeDensity(value: Density): void {
    setDensity(value);
    applyDensity(value);
  }

  /*
   * ⛔ F6-01: "Sign out" silently destroyed unsaved and unsuccessfully saved edits.
   * After `beginSignOut()` the network is closed for the tab (a synthetic `401`), and
   * the `beforeunload` handler with a closed session neither sends a beacon nor asks — so
   * there is no way to deliver what was typed AFTERWARD. Hence first the same thing that
   * `UnsavedGuard` does for router navigation: save and wait; the dialog — ONLY
   * if it failed. Safest for the data: without an explicit "Sign out" in the dialog
   * the user keeps their edits.
   */
  const [saveFailed, setSaveFailed] = useState(false);
  const flushing = useRef(false);

  async function requestSignOut(): Promise<void> {
    if (flushing.current) return;

    if (hasUnsavedChanges()) {
      flushing.current = true;
      const saved = await flushUnsaved(settleTimeoutMs).finally(() => {
        flushing.current = false;
      });

      if (!saved) {
        setSaveFailed(true);

        return;
      }
    }

    await signOut(queryClient);
  }

  const stay = (): void => {
    setSaveFailed(false);
  };

  const leave = (): void => {
    setSaveFailed(false);
    void signOut(queryClient);
  };

  return (
    <>
      <Menu shadow="md" width={260} position="bottom-end" withinPortal>
        <Menu.Target>
          {/*
           * ⚠ A button, not a `<Text>` with `onClick`: the keyboard needs an element
           * that can be reached with Tab and pressed with Space (`FR-14.19`), and
           * a screen reader needs a role that promises an action.
           */}
          <Button variant="subtle" size="xs">
            <span className="ecr-ellipsis ecr-user-name" title={userName}>{userName}</span>
          </Button>
        </Menu.Target>

        <Menu.Dropdown>
          <Stack gap="xs" p="xs">
            <div>
              <Text size="xs" c="dimmed" mb="xs" id="ecr-theme-label">
                {t('profile.theme')}
              </Text>

              {/*
               * ⚠ Three values, not a "dark: yes/no" toggle. `auto` is not
               * an extra option but the default state: a user whose system
               * goes dark in the evening would otherwise get a white screen across the whole monitor.
               */}
              <SegmentedControl
                fullWidth
                size="xs"
                value={colorScheme}
                onChange={(value) => {
                  setColorScheme(value as 'light' | 'dark' | 'auto');
                }}
                aria-labelledby="ecr-theme-label"
                data={[
                  { value: 'auto', label: t('profile.themeAuto') },
                  { value: 'light', label: t('profile.themeLight') },
                  { value: 'dark', label: t('profile.themeDark') },
                ]}
              />
            </div>

            <LanguageSwitcher />

            <TextSizeSwitcher />

            <div>
              <Text size="xs" c="dimmed" mb="xs" id="ecr-density-label">
                {t('profile.density')}
              </Text>

              <SegmentedControl
                fullWidth
                size="xs"
                value={rows}
                onChange={(value) => {
                  changeDensity(value as Density);
                }}
                aria-labelledby="ecr-density-label"
                data={[
                  { value: 'compact', label: t('profile.densityCompact') },
                  { value: 'comfortable', label: t('profile.densityComfortable') },
                ]}
              />
            </div>
          </Stack>

          <Divider />

          {items}

          <Menu.Item onClick={() => navigate(changePasswordPath)}>{t('password.title')}</Menu.Item>

          <Menu.Item onClick={() => void requestSignOut()}>
            <Group justify="space-between">{t('profile.logout')}</Group>
          </Menu.Item>
        </Menu.Dropdown>
      </Menu>

      {saveFailed && (
        <Modal opened onClose={stay} title={t('unsaved.title')}>
          <Text size="sm">{t('unsaved.body', { count: unsavedCount() })}</Text>

          <Group justify="flex-end" mt="md">
            {/* ⚠ Focus is on the SAFE action: `Enter` out of habit leaves the user with their data. */}
            <Button variant="default" data-autofocus onClick={stay} data-testid="unsaved-stay">
              {t('unsaved.stay')}
            </Button>

            <Button color="statusError" onClick={leave} data-testid="unsaved-leave">
              {t('unsaved.leave')}
            </Button>
          </Group>
        </Modal>
      )}
    </>
  );
}

/**
 * Sign-out.
 *
 * ⛔ A page reload, not a router transition. The session cookie is cleared by the
 * server, but the client memory keeps the `react-query` cache with the profile and
 * the previous user's data; on a shared computer in a dispatch room this
 * would mean the next person sees someone else's documents until they refresh the tab.
 *
 * ⚠ A sign-out error does not block sign-out: if the server is unavailable, the user
 * must still leave the screen, and the cookie will expire on its own.
 *
 * ⛔ A2-06: `beginSignOut()` — BEFORE the sign-out request. Otherwise polling and background
 * refetches that fired between the click and the reload went out already without the
 * cookie and produced `401` (and the redirect itself with `?from=`).
 *
 * ⛔ AN-108 / S2-03: the query cache is cleared EXPLICITLY, and the transition is `replace`, not
 * `assign`: a page with the user's data does not remain in history under "Back"
 * on the sign-in form (nor in bfcache — together with the shell's `no-store` and `pageshow` in
 * `main.tsx`). S2-05: other tabs learn about the sign-out immediately
 * (`announceSessionChange`), not from the first `401`.
 */
async function signOut(queryClient: QueryClient): Promise<void> {
  // ⛔ F6-01: the trace of unsaved edits (`lostEdits`) — before closing the network and
  // reloading; without unsaved edits this does nothing.
  recordBeforeSignOut();
  beginSignOut();

  try {
    await apiFetch<void>(LOGOUT_PATH, { method: 'POST' });
  } finally {
    queryClient.clear();
    announceSessionChange();
    window.location.replace('/login');
  }
}
