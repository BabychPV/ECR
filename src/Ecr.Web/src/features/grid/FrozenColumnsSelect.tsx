import { useId, type JSX } from 'react';
import { Group, NativeSelect, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import {
  FrozenDefaultChoice,
  FrozenNoneChoice,
  frozenChoices,
  frozenChoiceValue,
  frozenOverrideOfChoice,
} from './frozenChoices';

/**
 * The "Freeze columns" choice in the grid panel: Default / None / "Up to <column>" for the first columns.
 *
 * ⚠ A native `<select>`: keyboard-operable with a screen reader out of the box, and the label is a real
 * `<label for>`, not just `aria-label`. The value is the number of pinned columns together with the row
 * label column (`frozenColumns.ts`).
 */
export function FrozenColumnsSelect({
  columnNames,
  override,
  onChange,
}: {
  /** GRID column headers in display order (the label column is first, if there is one). */
  readonly columnNames: readonly string[];
  /** The user's choice; `undefined` - the default rule. */
  readonly override: number | undefined;
  readonly onChange: (override: number | undefined) => void;
}): JSX.Element | null {
  const id = useId();
  const choices = frozenChoices(columnNames);
  const current = frozenChoiceValue(override, columnNames.length);

  // A saved value outside the list (columns became fewer/more) is still shown honestly.
  if (!choices.some((choice) => choice.value === current)) {
    choices.push({ value: current, columnName: columnNames[Number(current) - 1] ?? '' });
  }

  if (columnNames.length < 2) return null;

  const data = choices.map((choice) => ({
    value: choice.value,
    label:
      choice.value === FrozenDefaultChoice
        ? t('grid.frozenColumns.default')
        : choice.value === FrozenNoneChoice
          ? t('grid.frozenColumns.none')
          : t('grid.frozenColumns.upTo', { column: choice.columnName ?? '' }),
  }));

  return (
    <Group gap="xs" wrap="nowrap" data-frozen-columns="">
      <Text component="label" htmlFor={id} size="sm">
        {t('grid.frozenColumns.label')}
      </Text>
      <NativeSelect
        id={id}
        size="xs"
        data={data}
        value={current}
        onChange={(event) => onChange(frozenOverrideOfChoice(event.currentTarget.value))}
      />
    </Group>
  );
}
