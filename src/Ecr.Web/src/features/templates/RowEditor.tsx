import type { JSX } from 'react';
import { Alert, Button, NumberInput, Select, Skeleton, Stack, Switch, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { formatMonthName } from '@/shared/format';
import { useSearchSelect } from '@/shared/theme/menuDefaults';
import { DialogFooter } from '@/shared/ui/FormModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import { rowKindLabel } from './enumLabels';
import { type RowBlocker, type RowDraft, RowKindOptions, whyCannotSaveRow } from './row';
import { useUnitOptions } from './useUnitOptions';
import { findUnit } from '@/features/units/unitChoice';

const MONTHS: readonly number[] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

/**
 * The fixed table row form — the third vertical slice of template structure
 * структури шаблону (`W5.2`), за зразком `SheetEditor.tsx` (`ФВ-2.1`,
 * `W5.0`) and `ColumnEditor.tsx`.
 */
export function RowEditor({
  draft,
  disabled,
  saving,
  onChange,
  onSubmit,
  onCancel,
  parentRows = [],
  hasRowMonths = false,
}: {
  draft: RowDraft;
  disabled: boolean;
  saving: boolean;
  onChange: (next: RowDraft) => void;
  onSubmit: () => void;
  onCancel: () => void;
  /** Rows of the same table — parent candidates (B-13); the row itself is dropped here. */
  parentRows?: readonly { readonly rowKey: string; readonly label: string | null; readonly parentRowKey?: string | null | undefined }[];
  /** A year sheet keeps such a table once for the year: only then a row has a month. */
  hasRowMonths?: boolean;
}): JSX.Element {
  const blocker = whyCannotSaveRow(draft);

  // ✎ B-13 (P-1206-FULL-UI-PASS): the parent row is a choice from the table row list, not a free-text key that
  // had to be remembered by heart. A key that is no longer among the rows (old data) stays an option — so that it
  // is visible and can be cleared.
  // ✎ fx-native-selects-rest AC-2: the row's descendants are dropped too — a parent-descendant would make a cycle.
  const descendants = new Set<string>([draft.rowKey]);
  for (let grew = true; grew; ) {
    grew = false;
    for (const row of parentRows) {
      if (row.parentRowKey != null && descendants.has(row.parentRowKey) && !descendants.has(row.rowKey)) {
        descendants.add(row.rowKey);
        grew = true;
      }
    }
  }
  const parentOptions = parentRows
    .filter((row) => !descendants.has(row.rowKey))
    .map((row) => ({ value: row.rowKey, label: row.label === null || row.label.length === 0 ? row.rowKey : `${row.label} (${row.rowKey})` }));
  const parentKey = draft.parentRowKey.trim();
  if (parentKey.length > 0 && !parentOptions.some((option) => option.value === parentKey)) {
    parentOptions.push({ value: parentKey, label: parentKey });
  }
  const parentValue = parentKey.length === 0 ? null : parentKey;
  // The row list is on the client: Enter takes the single match, Esc returns the search to the chosen one (`useSearchSelect`).
  const parentSearch = useSearchSelect(parentOptions, parentValue);

  // Tables with components in rows and months in columns: only the row can say in what unit its numbers are.
  const { units, unitOptions } = useUnitOptions(true);
  const unitValue = draft.unitId === null ? null : String(draft.unitId);
  const unitSearch = useSearchSelect(unitOptions, unitValue);

  return (
    <Stack gap="sm">
      <TextInput
        label={t('rows.rowKey')}
        description={t('rows.rowKeyHint')}
        value={draft.rowKey}
        disabled={disabled || !draft.isNew}
        onChange={(event) => onChange({ ...draft, rowKey: event.currentTarget.value })}
      />

      <LocalizedInput
        label={t('rows.label')}
        description={t('rows.labelHint')}
        value={draft.labelL10n}
        onChange={(labelL10n) => onChange({ ...draft, labelL10n })}
      />

      <Select
        label={t('rows.rowKind')}
        description={t('rows.rowKindHint')}
        data={RowKindOptions.map((kind) => ({ value: kind, label: rowKindLabel(kind) }))}
        value={draft.rowKind}
        disabled={disabled || !draft.isNew}
        allowDeselect={false}
        onChange={(value) => {
          if (value !== null) onChange({ ...draft, rowKind: value as RowDraft['rowKind'] });
        }}
      />

      <NumberInput
        label={t('rows.ordinal')}
        description={t('rows.ordinalHint')}
        disabled={disabled}
        value={draft.ordinal ?? ''}
        onChange={(value) =>
          onChange({ ...draft, ordinal: typeof value === 'number' ? value : draft.ordinal })
        }
      />

      <Select
        label={t('rows.parentRowKey')}
        description={t('rows.parentRowKeyHint')}
        disabled={disabled}
        clearable
        data={parentOptions}
        value={parentValue}
        {...parentSearch}
        onChange={(value) => onChange({ ...draft, parentRowKey: value ?? '' })}
      />

      {hasRowMonths && (
        <Select
          label={t('rows.month')}
          description={t('rows.monthHint')}
          placeholder={t('rows.monthNone')}
          data={MONTHS.map((month) => ({ value: String(month), label: formatMonthName(month) }))}
          value={draft.monthNumber === null ? null : String(draft.monthNumber)}
          disabled={disabled}
          clearable
          onChange={(value) => onChange({ ...draft, monthNumber: value === null ? null : Number(value) })}
        />
      )}

      {units.error !== null && <ErrorAlert error={units.error} onRetry={() => void units.refetch()} />}

      {units.error === null && units.isPending && <Skeleton height={60} radius="sm" data-unit-select="pending" />}

      {units.error === null && !units.isPending && (
        <Select
          label={t('rows.unit')}
          description={t('rows.unitHint')}
          placeholder={t('rows.unitNone')}
          disabled={disabled}
          clearable
          nothingFoundMessage={t('columns.unitEmpty')}
          data={unitOptions}
          filter={findUnit}
          value={unitValue}
          {...unitSearch}
          onChange={(value) => onChange({ ...draft, unitId: value === null ? null : Number(value) })}
        />
      )}

      <Switch
        label={t('rows.readOnly')}
        description={t('rows.readOnlyHint')}
        disabled={disabled}
        checked={draft.isReadOnly}
        onChange={(event) => onChange({ ...draft, isReadOnly: event.currentTarget.checked })}
      />

      {draft.isCalculated && (
        <TextInput
          label={t('rows.calculationTarget')}
          description={t('rows.calculationTargetHint')}
          value={draft.calculationTarget}
          disabled={disabled}
          onChange={(event) => onChange({ ...draft, calculationTarget: event.currentTarget.value })}
        />
      )}

      {!draft.hasFullLabel && <Alert color="statusWarning">{t('rows.partialLabelWarning')}</Alert>}

      {blocker !== null && <Alert color="statusWarning">{blockerLabel(blocker)}</Alert>}

      <DialogFooter>
        <Button variant="default" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
        <Button disabled={disabled || blocker !== null} data-dialog-primary loading={saving} onClick={onSubmit}>
          {t('rows.save')}
        </Button>
      </DialogFooter>
    </Stack>
  );
}

/** The label of the reason why saving is not possible yet. */
function blockerLabel(blocker: RowBlocker): string {
  switch (blocker) {
    case 'RowKey':
      return t('rows.errRowKey');
    case 'Label':
      return t('rows.errLabel');
    default:
      return blocker;
  }
}
