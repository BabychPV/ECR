import { useEffect, useState, type JSX } from 'react';
import { Select, Stack, Text, Textarea } from '@mantine/core';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import type { PermitTypeColumn, PermitTypeTable } from '../api/types';
import { scopeKeyOf, withListScope, type ListScopeKey } from './draftModel';
import { textOf } from './labels';
import { useSharedRegistries } from './lookups';

export interface ChoicesFromProps {
  readonly column: PermitTypeColumn;
  /** Tables of the type other than its own: values can be taken from them ("table of the same permit"). */
  readonly otherTables: readonly PermitTypeTable[];
  readonly editable: boolean;
  readonly onChange: (next: PermitTypeColumn) => void;
}

/**
 * Values of the "only for type" list from text: one per line OR separated by ";" (human 02.11: "separated by semicolon"), both
 * ways together; spaces at the edges trimmed, empty ones dropped.
 */
export function choicesFromText(text: string): string[] {
  return text
    .split(/[\n;]/)
    .map((line) => line.trim())
    .filter((line) => line !== '');
}

/**
 * "Choices come from" block of the inspector (mockup: `choicesBlock`): three list scopes and a field under
 * the chosen one. Model — `features/permits/lib/pickerScope.ts` (`shared | type | permit`); in the contract
 * they correspond to `SharedRegistry | TypeOnly | SamePermitTable` (`ListScopes`).
 */
export function ChoicesFrom({ column, otherTables, editable, onChange }: ChoicesFromProps): JSX.Element {
  const scope = scopeKeyOf(column) ?? 'shared';
  const registries = useSharedRegistries(scope === 'shared');
  const [text, setText] = useState((column.choices ?? []).join('\n'));

  // Another column or another scope — the text is taken from it, not from what was typed in the previous one.
  useEffect(() => {
    setText((column.choices ?? []).join('\n'));
    // Only when the column or scope changes: otherwise every keypress would overwrite what was typed (an empty string).
  }, [column.code, column.listScope]);

  const switchTo = (next: string | null): void => {
    if (next === null || next === scope) return;
    onChange(withListScope(column, next as ListScopeKey, otherTables.map((table) => table.code)));
  };

  const registryData = (registries.data ?? [])
    .map((registry) => ({ value: registry.code, label: `${localized(registry.nameL10n) || registry.code} (${registry.code})` }))
    .sort((a, b) => a.label.localeCompare(b.label));
  if (column.listRegistryCode !== null && !registryData.some((item) => item.value === column.listRegistryCode)) {
    registryData.unshift({ value: column.listRegistryCode, label: column.listRegistryCode });
  }

  return (
    <Stack gap="md">
      <Select
        label={t('permits.editor.choices.from')}
        value={scope}
        onChange={switchTo}
        disabled={!editable}
        allowDeselect={false}
        data={[
          { value: 'shared', label: t('permits.editor.choices.shared') },
          { value: 'type', label: t('permits.editor.choices.type') },
          { value: 'permit', label: t('permits.editor.choices.permit') },
        ]}
      />
      {scope === 'shared' && (
        <>
          <Select
            label={t('permits.editor.choices.registry')}
            description={t('permits.editor.choices.registryHint')}
            value={column.listRegistryCode}
            onChange={(value) => onChange({ ...column, listRegistryCode: value })}
            disabled={!editable}
            searchable
            nothingFoundMessage={t('permits.editor.choices.noRegistries')}
            data={registryData}
          />
          {registries.isError && <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />}
        </>
      )}
      {scope === 'type' && (
        <Textarea
          label={t('permits.editor.choices.values')}
          description={t('permits.editor.choices.valuesHint')}
          autosize
          minRows={5}
          value={text}
          disabled={!editable}
          onChange={(event) => {
            setText(event.currentTarget.value);
            onChange({ ...column, choices: choicesFromText(event.currentTarget.value) });
          }}
        />
      )}
      {scope === 'permit' &&
        (otherTables.length === 0 ? (
          <Text size="sm" c="dimmed">
            {t('permits.editor.choices.noOtherTables')}
          </Text>
        ) : (
          <Select
            label={t('permits.editor.choices.table')}
            description={t('permits.editor.choices.tableHint')}
            value={column.siblingTableCode}
            onChange={(value) => onChange({ ...column, siblingTableCode: value })}
            disabled={!editable}
            allowDeselect={false}
            data={otherTables.map((table) => ({ value: table.code, label: textOf(table.nameL10n) || table.code }))}
          />
        ))}
    </Stack>
  );
}
