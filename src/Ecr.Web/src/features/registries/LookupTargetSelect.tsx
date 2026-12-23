import type { JSX } from 'react';
import { Box, CheckIcon, Group, Select, Text, type ComboboxItem, type ComboboxParsedItem, type OptionsFilter } from '@mantine/core';
import type { LookupTargetData, LookupTargetOption } from './lookupTargetOptions';

/**
 * Target search by name AND by description (KIT §6.8.1): case does not matter, a group without matches disappears from the opened list.
 * Without a search string - everything as is.
 */
export const lookupTargetFilter: OptionsFilter = ({ options, search }) => {
  const needle = search.trim().toLowerCase();
  if (needle === '') return options;

  const matches = (item: ComboboxItem): boolean =>
    item.label.toLowerCase().includes(needle) ||
    ((item as Partial<LookupTargetOption>).description ?? '').toLowerCase().includes(needle);
  const result: ComboboxParsedItem[] = [];

  for (const option of options) {
    if ('group' in option) {
      const items = option.items.filter(matches);
      if (items.length > 0) result.push({ ...option, items });
    } else if (matches(option)) {
      result.push(option);
    }
  }

  return result;
};

export interface LookupTargetSelectProps {
  readonly label: string;
  readonly description?: string | undefined;
  readonly disabled?: boolean;
  readonly nothingFoundMessage: string;
  readonly data: LookupTargetData;
  /** The identifier of the chosen target; `null` - not chosen. */
  readonly value: number | null;
  readonly onChange: (next: number | null) => void;
}

/**
 * Lookup target choice for the template header (`HeaderFieldEditor`) and column (`ColumnEditor`): ONE component for both places
 * (KIT §6.8.1). The "Permits" (type headers and type groups) and "Dictionaries" groups come ready from
 * `lookupTargetSelectData`; a type group option is two-line - a name and a muted description (one line, the full text in `title`).
 *
 * ⚠ The chosen value in the field - one line (`label`); the description only in the opened list. The description is part of the option's accessible name
 * (the option content), so a screen reader hears it too; `aria-describedby` on the option itself Mantine does not let us set via `renderOption`.
 */
export function LookupTargetSelect({
  label,
  description,
  disabled = false,
  nothingFoundMessage,
  data,
  value,
  onChange,
}: LookupTargetSelectProps): JSX.Element {
  return (
    <Select
      label={label}
      description={description}
      disabled={disabled}
      searchable
      nothingFoundMessage={nothingFoundMessage}
      data={data}
      filter={lookupTargetFilter}
      // ⚠ A string, not a number: Mantine `Select` always works with a text `value`.
      value={value === null ? null : String(value)}
      onChange={(next) => onChange(next === null ? null : Number(next))}
      renderOption={({ option, checked }) => {
        const second = (option as Partial<LookupTargetOption>).description;

        return (
          <Group gap="xs" wrap="nowrap" style={{ width: '100%' }}>
            <Box style={{ flex: 1, minWidth: 0 }}>
              <Text size="sm">{option.label}</Text>
              {second !== undefined && (
                <Text size="xs" c="dimmed" truncate="end" title={second} data-lookup-target-description="">
                  {second}
                </Text>
              )}
            </Box>
            {checked && <CheckIcon size={12} />}
          </Group>
        );
      }}
    />
  );
}
