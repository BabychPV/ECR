import type { MantineThemeComponents } from '@mantine/core';
import { closeModalButtonProps } from '@/shared/ui/a11yLabels';
import { submitOnEnter } from '@/shared/ui/dialogEnter';
import './dialogDefaults.css';

/**
 * Дефолти діалогів і полів (G1/G2 тестера 06.12, картка `integ-fx-ui-dialogs-fields`): правило — у темі, а не в
 * кожному з ~170 діалогів і ~сотень полів поодинці. Підключені в `theme.ts` одним розгортанням у кінці `components`,
 * тож `Modal`/`Drawer` тут ПОВТОРЮЮТЬ попередні дефолти теми (тривалість переходу, підпис хрестика) і додають свої.
 *
 * - **Поле** (`InputWrapper`, а через нього `TextInput`, `Textarea`, `NumberInput`, `Select`, `DateInput`…): опис
 *   (`description`) — ПІД полем, а не між підписом і полем. Підказка лише в одного поля ряду більше не опускає його
 *   рамку нижче сусідів: підписи й рамки ряду стоять на одній лінії (B-07 «Valid from/to», B-08 «Table/Row shape»,
 *   C-04, A-16). Помилка — як і була, під полем.
 * - **Діалог** (`Modal`): `Enter` у полі натискає основну кнопку (`dialogEnter.ts`); прокрутку сторінки під діалогом
 *   тримає сам документ (`dialogDefaults.css`), а не поле праворуч у `body` — відкриття діалогу більше не зсуває
 *   сторінку на ширину смуги прокрутки (C-05 «зсув 15 px»).
 */
export const dialogComponents: MantineThemeComponents = {
  InputWrapper: { defaultProps: { inputWrapperOrder: ['label', 'input', 'description', 'error'] } },
  Modal: {
    defaultProps: {
      transitionProps: { duration: 150 },
      closeButtonProps: closeModalButtonProps,
      onKeyDown: submitOnEnter,
      removeScrollProps: { removeScrollBar: false },
    },
  },
  Drawer: {
    defaultProps: {
      transitionProps: { duration: 150 },
      removeScrollProps: { removeScrollBar: false },
    },
  },
};
