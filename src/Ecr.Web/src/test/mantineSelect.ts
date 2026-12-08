import { fireEvent, screen } from '@testing-library/react';

/**
 * Вибір опції в `Select` Mantine у vitest: рідного `<select>` немає, тож `selectOptions` не працює.
 * Поле — `textbox` за підписом; список — `option` у порталі (✎ fx-native-selects-rest).
 */
export async function chooseOption(field: HTMLElement, option: string | RegExp): Promise<void> {
  fireEvent.click(field);
  fireEvent.click(await screen.findByRole('option', { name: option }));
}
