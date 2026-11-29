import { lazy, Suspense, type JSX } from 'react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider } from '@tanstack/react-query';
import { RouterProvider } from 'react-router-dom';
import { applyDensity, density } from '@/shared/theme/preferences';
import { applyTextSize, textSize } from '@/shared/theme/textSize';
import { mantineProviderProps } from '@/shared/theme/provider';
import { loadNotifications } from './lazyNotifications';
import { createQueryClient } from './queryClient';
import { router } from './router';
import { NewVersionBanner } from './staleVersion';

import '@/shared/theme/motion.css';

/*
 * ✎ Бюджет D-132: контейнер тостів (`<Notifications />` разом із `react-transition-group`) — ледачим чанком. Тости
 * живуть у сховищі (`notifications.show`, статично), тож показ до появи контейнера не губиться: змонтований контейнер
 * читає поточний стан сховища. Чанк вантажиться одразу після першого рендера, паралельно з чанком сторінки.
 */
const Notifications = lazy(() => loadNotifications(() => import('@ecr/notifications-container')));

/*
 * ⛔ `cell-states.css` тут НЕ імпортується (D-132, бюджет маршруту). Це 23 КБ
 * (7 КБ gzip) стилів сітки й станів комірок, які вантажилися у ВХІДНИЙ чанк, тобто
 * на кожен маршрут, хоча вживає їх лише сітка документа: імпорт стоїть у
 * `features/grid/DocumentGrid.tsx` (лінивий чанк `SheetTables`) і в
 * `pages/KitchenSinkPage.tsx` (зразки станів). Повернути його сюди — знову
 * додати 7 КБ до кожного маршруту, і `npm run budget` це покаже.
 */

/*
 * ⚠ Створення клієнта переїхало у `queryClient.ts` не заради охайності: разом
 * із ним туди переїхала страхувальна сітка `MutationCache.onError` (`UI-00`),
 * а перевірити її можна лише на клієнті, створеному в тесті. Модульна змінна
 * в `App.tsx` такої можливості не давала — тест отримував би той самий
 * екземпляр, що й застосунок, з його кешем і сповіщеннями.
 */
const queryClient = createQueryClient();

/*
 * ⛔ Щільність застосовується ДО першого рендера, а не в `useEffect`.
 * Інакше перший кадр малюється зі стандартною висотою рядка, і таблиця на
 * тисячу рядків смикається на очах у користувача при кожному відкритті.
 */
applyDensity(density());
applyTextSize(textSize());

/** Корінь застосунку. */
export function App(): JSX.Element {
  return (
    /*
     * ⚠ `theme` — та сама тема, що й у `theme.ts`, і єдина: другого виклику
     * `createTheme` в застосунку немає навмисно (`ФВ-14.11`). Обидві теми
     * (світла й темна) виводяться з неї, а `auto` бере системну — користувач,
     * який працює в темній системі, не отримує білого спалаху на весь екран.
     *
     * ⚠ `cssVariablesResolver` передається ТУТ, і іншого місця для нього немає:
     * Mantine приймає його лише як проп `MantineProvider` (`UI-01`). Саме він
     * виводить `--ecr-*` і перебиває чотири власні змінні Mantine (тло, текст,
     * приглушений текст, межа поля) — без нього токени макета лишилися б у
     * `theme.ts` і не дійшли б до жодного CSS.
     *
     * ⛔ Разом із темою він приходить ОДНИМ об'єктом (`mantineProviderProps`),
     * а не двома пропами, і це не стиль: приладдя набору a11y будує власний
     * провайдер, і коли `UI-01` додав резолвер лише сюди, два з семи гейтів
     * почали перевіряти застосунок на дефолтних змінних Mantine. Спільний
     * об'єкт робить таку розбіжність неможливою за побудовою.
     */
    <MantineProvider {...mantineProviderProps} defaultColorScheme="auto">
      <QueryClientProvider client={queryClient}>
        <Suspense fallback={null}>
          {/* ✎ P-1124-1 (UI-прохід 24.11): тости справа вгорі перекривали дії заголовка сторінки (Save / Publish
              редактора скрипта, «New version» тощо). Зверху по центру й нижче за шапку застосунку (40 px, відступ —
              controls.css, лише для [data-position="top-center"]) вони не лягають ні на дії (праворуч), ні на нижні
              панелі документа (стрічка аркушів, інспектор, чат таблиці). ⛔ Не style на <Notifications>: Mantine
              ставить його на КОЖЕН із шести контейнерів, і нижні розтягувались на всю висоту, перехоплюючи кліки. */}
          <Notifications position="top-center" />
        </Suspense>

        {/*
         * ⚠ Банер «встановлено нову версію» (`DAT-08`) — ПОЗА
         * `RouterProvider`: відмова завантаження чанка стається і без
         * переходу (прогрів за наведенням, `useRoutePrefetch.ts`), тож
         * прив'язувати банер до маршруту означало б не показати його саме в
         * тому випадку, який трапляється першим.
         */}
        <NewVersionBanner />

        <RouterProvider router={router} />
      </QueryClientProvider>
    </MantineProvider>
  );
}
