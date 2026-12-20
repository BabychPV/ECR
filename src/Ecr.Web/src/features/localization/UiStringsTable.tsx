import { memo, type JSX, type Ref } from 'react';
import { Badge, Button, Group, Table, Text, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import './uiStringsTable.css';

interface UiStringsTableProps {
  /** Keys drawn right now (already filtered and cut to the batch). */
  visible: string[];
  /** Whether there is more to draw — then the beacon stands as the last row. */
  hasMore: boolean;
  sentinel: Ref<HTMLDivElement>;
  strings: Record<string, string>;
  original: Record<string, string>;
  isDefault: boolean;
  /** ✎ C-01: the language of the «Translation» column — «Edit» and «Revert» are written in it. */
  lang: string;
  /** ✎ C-01: keys with a translation written by a person («changed», the action «Restore default»). */
  customized: ReadonlySet<string>;
  editingKey: string | null;
  draft: string;
  saving: boolean;
  onDraftChange: (value: string) => void;
  onEdit: (key: string, initial: string) => void;
  onCancel: () => void;
  onSave: (key: string) => void;
  onRevert: (key: string) => void;
}

/**
 * Table of the string catalogue (`UiStringsPage`).
 *
 * ⛔ `memo` — part of the fix of a live defect (2026-09-24): typing in
 * «Filter by key» re-rendered this table (up to 100 rows × 4 cells)
 * SYNCHRONOUSLY on every character — up to 227 ms per character (dev). Now the page
 * filters with `useDeferredValue`: the urgent update changes only the input field,
 * while this table — with unchanged props — does not render until the
 * deferred render with the new filter arrives. So all props from the page must
 * be stable (`useMemo`/`useCallback`).
 */
export const UiStringsTable = memo(function UiStringsTable({
  visible,
  hasMore,
  sentinel,
  strings,
  original,
  isDefault,
  lang,
  customized,
  editingKey,
  draft,
  saving,
  onDraftChange,
  onEdit,
  onCancel,
  onSave,
  onRevert,
}: UiStringsTableProps): JSX.Element {
  return (
    <Table striped className="ecr-sticky-head ecr-ui-strings-table">
      <Table.Thead>
        <Table.Tr>
          <Table.Th>{t('uiStrings.key')}</Table.Th>
          <Table.Th>{t('uiStrings.original')}</Table.Th>
          <Table.Th>
            {t('uiStrings.translation')}
            {/* ✎ C-01: the language «Edit» is written into — visible in the column itself, not only in the selector above. */}
            <Text component="span" size="xs" c="dimmed" ml="xs" data-testid="ui-strings-column-language">
              {lang}
            </Text>
          </Table.Th>
          <Table.Th />
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {visible.map((key) => {
          const value = strings[key] ?? '';
          const source = original[key] ?? '';

          // ⛔ The «no translation» sign: the value literally coincides with
          // the original. The server substitutes a missing translation with the default
          // language, so emptiness is never visible in the catalogue —
          // and that is exactly why an untranslated interface looks translated.
          const untranslated = !isDefault && value === source;

          return (
            <Table.Tr key={key}>
              {/* ⚠ `data-allow-dotted`: the catalogue key here is the editor's DATA,
                  not an untranslated label (guard `ФВ-14.9`, `D-138`). */}
              <Table.Td data-allow-dotted>
                <Text size="xs">{key}</Text>
              </Table.Td>
              <Table.Td>{source}</Table.Td>
              <Table.Td>
                {editingKey === key ? (
                  <TextInput
                    size="xs"
                    aria-label={`${t('uiStrings.translation')} · ${key}`}
                    value={draft}
                    onChange={(event) => onDraftChange(event.currentTarget.value)}
                    data-autofocus
                  />
                ) : (
                  <Group gap="xs">
                    <Text>{value}</Text>
                    {untranslated && (
                      <Badge size="xs" color="statusWarning" variant="light">
                        {t('uiStrings.untranslated')}
                      </Badge>
                    )}
                    {customized.has(key) && (
                      <Badge size="xs" variant="light" data-ui-string-changed="">
                        {t('uiStrings.changed')}
                      </Badge>
                    )}
                  </Group>
                )}
              </Table.Td>
              <Table.Td>
                <Group gap="xs" justify="flex-end">
                  {editingKey === key ? (
                    <>
                      <Button size="xs" variant="subtle" onClick={onCancel}>
                        {t('common.cancel')}
                      </Button>
                      <Button size="xs" loading={saving} onClick={() => onSave(key)}>
                        {t('common.save')}
                      </Button>
                    </>
                  ) : (
                    <>
                      {customized.has(key) && (
                        <Button
                          size="xs"
                          variant="subtle"
                          loading={saving}
                          onClick={() => onRevert(key)}
                          data-action="revert-ui-string"
                        >
                          {t('uiStrings.revert')}
                        </Button>
                      )}
                    <Button
                      size="xs"
                      variant="subtle"
                      // ⚠ The field opens with an EMPTY value for
                      // an untranslated key: a substituted original here is
                      // the easiest way to «translate» a hundred rows by pressing
                      // «save» a hundred times.
                      onClick={() => onEdit(key, untranslated ? '' : value)}
                    >
                      {t('uiStrings.edit')}
                    </Button>
                    </>
                  )}
                </Group>
              </Table.Td>
            </Table.Tr>
          );
        })}

        {/* ⛔ The beacon is the LAST ROW of the table, not a neighbouring block:
            a `<div>` between `<tbody>` and `</table>` is thrown out of the table by the browser
            (foster parenting), and the observer would watch an element that
            stands NOT where it seems in the code.

            ⚠ The row exists ONLY while there is more to draw: otherwise it would stay
            as an empty tail of the striped table forever. */}
        {hasMore && (
          <Table.Tr data-testid="ui-strings-sentinel">
            <Table.Td colSpan={4}>
              <div ref={sentinel} aria-hidden="true" />
            </Table.Td>
          </Table.Tr>
        )}
      </Table.Tbody>
    </Table>
  );
});
