import type { MantineThemeComponents } from '@mantine/core';

/**
 * Дефолти діалогів і полів (G1/G2 тестера 06.12, картка `integ-fx-ui-dialogs-fields`): правило — у темі, а не в
 * кожному з ~170 діалогів і ~сотень полів поодинці. Підключені в `theme.ts`: `dialogComponents` — розгортанням у
 * кінці `components`, `modalScrollDefaults` — у дефолтах `Modal` (не повторюючи їх тут: точка входу на межі D-132).
 *
 * - **Поле** (`InputWrapper`, а через нього `TextInput`, `Textarea`, `NumberInput`, `Select`, `DateInput`…): опис
 *   (`description`) — ПІД полем, а не між підписом і полем. Підказка лише в одного поля ряду більше не опускає його
 *   рамку нижче сусідів: підписи й рамки ряду стоять на одній лінії (B-07 «Valid from/to», B-08 «Table/Row shape»,
 *   C-04, A-16). Помилка — як і була, під полем.
 * - **Діалог** (`Modal`): `react-remove-scroll` Mantine не ховає смугу прокрутки сторінки й не ставить замість неї поле
 *   праворуч у `body` — відкриття діалогу більше не зсуває сторінку й фіксовану шапку на 15 px (C-05). Колесо й дотик
 *   поза діалогом він і далі блокує, тож сторінка під модалкою не прокручується.
 *   `Enter` = основна дія — в оболонці `FormModal`/`ResizableModal` (`dialogEnter.ts`), а не тут: точка входу
 *   спільна для всіх маршрутів, і бюджет `D-132` (250 КБ gzip) у `DocumentPage` вичерпано до сотень байтів.
 */
/** `Modal`: смуга прокрутки сторінки лишається на місці (без поля в `body`) — нічого не зсувається. */
export const modalScrollDefaults = { removeScrollProps: { removeScrollBar: false } } as const;

export const dialogComponents: MantineThemeComponents = {
  InputWrapper: { defaultProps: { inputWrapperOrder: ['label', 'input', 'description', 'error'] } },
};
