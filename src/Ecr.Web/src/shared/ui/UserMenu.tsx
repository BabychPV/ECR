import { useRef, useState, type JSX } from 'react';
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
 * Профіль користувача: тема, мова, щільність, зміна пароля, вихід
 * (`ФВ-14.14`, `ФВ-14.15`, `ФВ-14.9`, `D-131`).
 *
 * ⚠ Усі перемикачі — тут, а не в «Налаштуваннях»: окремої сторінки
 * налаштувань у системі немає, і заводити її заради жменьки перемикачів
 * означало б ще один пункт меню, який відкривають двічі за весь час роботи.
 *
 * ✎ `R-14`: сторінка зміни пароля до цього була доступна лише примусовим
 * редиректом на `mustChangePassword` — людина, що хотіла змінити пароль
 * добровільно, шляху на екран не мала взагалі. Напис — `password.title` (той
 * самий ключ, що й заголовок сторінки): нового рядка каталогу заводити не
 * треба, а текст на пункті меню й на сторінці, яку він відкриває, — той самий.
 *
 * ⛔ Шлях приходить ПРОПОМ (`changePasswordPath`), а не з `@/app/routes`
 * напряму: `shared/ui` лежить НИЖЧЕ `app` у дозволених напрямках імпорту
 * (`ClientLayerRulesTests.Шари_клієнта_імпортують_лише_вниз`), і прямий
 * імпорт `routes` звідси — саме те порушення, яке цей сторож ловить.
 * `AppLayout.tsx` (шар `app`) передає `routes.changePassword.path`.
 */
export function UserMenu({
  userName,
  changePasswordPath,
  settleTimeoutMs = UnsavedSettleMs,
}: {
  userName: string;
  changePasswordPath: string;
  /** Скільки чекати на збереження перед виходом (проп — заради тестів, як в `UnsavedGuard`). */
  settleTimeoutMs?: number;
}): JSX.Element {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const { colorScheme, setColorScheme } = useMantineColorScheme();
  // ⚠ Підписка (`shared/theme/preferences.ts`), а не власний `useState`:
  // компонент сам перечитує щільність, що прийшла ЗВІДКИ ЗАВГОДНО (клік
  // нижче, `usePreferenceSync` після відповіді сервера, `KitchenSinkPage`).
  // Батько (`AppLayout`) більше НЕ форсує ремонт через `key` — той хак
  // губив відкритий стан `Menu`, а не «оновлював» перемикач.
  const rows = useDensity();

  function changeDensity(value: Density): void {
    setDensity(value);
    applyDensity(value);
  }

  /*
   * ⛔ F6-01: «Вийти» мовчки знищував незбережені й невдало збережені правки.
   * Після `beginSignOut()` мережа для вкладки закрита (синтетичний `401`), а
   * обробник `beforeunload` за закритого сеансу не шле маячка й не питає — тож
   * довезти набране ПОТІМ уже нічим. Тому спершу — те саме, що робить
   * `UnsavedGuard` для навігації роутера: зберегти й дочекатися; діалог — ЛИШЕ
   * якщо не вдалося. Найбезпечніше для даних: без явного «Вийти» в діалозі
   * людина лишається з правками.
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
           * ⚠ Кнопка, а не `<Text>` із `onClick`: клавіатурі потрібен елемент,
           * на який можна перейти табом і натиснути пробілом (`ФВ-14.19`), а
           * читалці — роль, що обіцяє дію.
           */}
          <Button variant="subtle" size="xs">
            <span className="ecr-ellipsis">{userName}</span>
          </Button>
        </Menu.Target>

        <Menu.Dropdown>
          <Stack gap="xs" p="xs">
            <div>
              <Text size="xs" c="dimmed" mb="xs" id="ecr-theme-label">
                {t('profile.theme')}
              </Text>

              {/*
               * ⚠ Три значення, а не перемикач «темна: так/ні». `auto` — це не
               * зайвий варіант, а стан за замовчуванням: людина, у якої система
               * увечері темніє, інакше отримувала б білий екран на весь монітор.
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
            {/* ⚠ Фокус — на БЕЗПЕЧНІЙ дії: `Enter` за звичкою лишає людину з її даними. */}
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
 * Вихід.
 *
 * ⛔ Перезавантаження сторінки, а не перехід роутером. Cookie сеансу гасить
 * сервер, але в пам'яті клієнта лишається кеш `react-query` з профілем і
 * даними попереднього користувача; на спільному комп'ютері в диспетчерській це
 * означало б, що наступний бачить чужі документи, доки не оновить вкладку.
 *
 * ⚠ Помилка виходу не блокує вихід: якщо сервер недоступний, користувач усе
 * одно має піти з екрана, а cookie протухне сама.
 *
 * ⛔ A2-06: `beginSignOut()` — ДО запиту виходу. Інакше опитування й фонові
 * перезапити, що спрацювали між кліком і перезавантаженням, ішли вже без
 * cookie і давали `401` (і власне перенаправлення з `?from=`).
 *
 * ⛔ AN-108 / S2-03: кеш запитів очищається ЯВНО, а перехід — `replace`, не
 * `assign`: сторінка з даними користувача не лишається в історії під «Назад»
 * на формі входу (і в bfcache — разом із `no-store` оболонки й `pageshow` у
 * `main.tsx`). S2-05: інші вкладки дізнаються про вихід одразу
 * (`announceSessionChange`), а не з першого `401`.
 */
async function signOut(queryClient: QueryClient): Promise<void> {
  // ⛔ F6-01: слід незбереженого (`lostEdits`) — до закриття мережі й
  // перезавантаження; без незбереженого це нічого не робить.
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
