import type { MantineThemeComponents } from '@mantine/core';

/**
 * Dialog and field defaults (G1/G2 of the tester 06.12, card `integ-fx-ui-dialogs-fields`): the rule lives in the theme, not in
 * each of ~170 dialogs and ~hundreds of fields one by one. Wired into `theme.ts` by spreading at the end of `components`.
 *
 * - **Field** (`InputWrapper`, and through it `TextInput`, `Textarea`, `NumberInput`, `Select`, `DateInput`…): the description
 *   (`description`) goes BELOW the field, not between the label and the field. A hint on just one field of a row no longer pushes its
 *   frame below its neighbours: the labels and frames of a row stand on one line (B-07 «Valid from/to», B-08 «Table/Row shape»,
 *   C-04, A-16). The error stays as it was, under the field.
 * - **Option group** (`Radio.Group`, `Checkbox.Group`) — an exception: the description goes BEFORE the options.
 * - `Enter` = the primary action and "Discard?" — in the `FormModal`/`ResizableModal` shell (`dialogEnter.ts`, `dialogGuard.tsx`),
 *   not here: the entry point is shared by all routes, budget `D-132`. The page shift when a modal opens (C-05) has already been
 *   removed on `main` (b47, `appHeaderScrollLock.css`; e2e `headerOverlayScroll.spec.ts`) — Mantine's scroll lock
 *   stays as is.
 */
export const dialogComponents: MantineThemeComponents = {
  InputWrapper: { defaultProps: { inputWrapperOrder: ['label', 'input', 'description', 'error'] } },
  // ✎ fx-dialogs-lows (AC-4): option group — the description goes BEFORE the options (under the "field" it would lie under the last option).
  RadioGroup: { defaultProps: { inputWrapperOrder: ['label', 'description', 'input', 'error'] } },
  CheckboxGroup: { defaultProps: { inputWrapperOrder: ['label', 'description', 'input', 'error'] } },
};
