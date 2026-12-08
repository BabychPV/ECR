import type { MantineThemeComponents } from '@mantine/core';

/**
 * Дефолти діалогів і полів (G1/G2 тестера 06.12, картка `integ-fx-ui-dialogs-fields`): правило — у темі, а не в
 * кожному з ~170 діалогів і ~сотень полів поодинці. Підключені в `theme.ts` розгортанням у кінці `components`.
 *
 * - **Поле** (`InputWrapper`, а через нього `TextInput`, `Textarea`, `NumberInput`, `Select`, `DateInput`…): опис
 *   (`description`) — ПІД полем, а не між підписом і полем. Підказка лише в одного поля ряду більше не опускає його
 *   рамку нижче сусідів: підписи й рамки ряду стоять на одній лінії (B-07 «Valid from/to», B-08 «Table/Row shape»,
 *   C-04, A-16). Помилка — як і була, під полем.
 * - **Група варіантів** (`Radio.Group`, `Checkbox.Group`) — виняток: опис ПЕРЕД варіантами.
 * - `Enter` = основна дія й «Discard?» — в оболонці `FormModal`/`ResizableModal` (`dialogEnter.ts`, `dialogGuard.tsx`),
 *   а не тут: точка входу спільна для всіх маршрутів, бюджет `D-132`. Зсув сторінки при відкритті модалки (C-05) уже
 *   прибрано на `main` (b47, `appHeaderScrollLock.css`; e2e `headerOverlayScroll.spec.ts`) — блокування прокрутки
 *   Mantine лишається як є.
 */
export const dialogComponents: MantineThemeComponents = {
  InputWrapper: { defaultProps: { inputWrapperOrder: ['label', 'input', 'description', 'error'] } },
  // ✎ fx-dialogs-lows (AC-4): група варіантів — опис ПЕРЕД варіантами (під «полем» він лежав би під останнім варіантом).
  RadioGroup: { defaultProps: { inputWrapperOrder: ['label', 'description', 'input', 'error'] } },
  CheckboxGroup: { defaultProps: { inputWrapperOrder: ['label', 'description', 'input', 'error'] } },
};
