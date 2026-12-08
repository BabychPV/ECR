import type { JSX } from 'react';
import { Alert, Button, NumberInput, Select, Stack, Switch, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useSearchSelect } from '@/shared/theme/menuDefaults';
import { DialogFooter } from '@/shared/ui/FormModal';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import { rowKindLabel } from './enumLabels';
import { type RowBlocker, type RowDraft, RowKindOptions, whyCannotSaveRow } from './row';

/**
 * Форма рядка фіксованої таблиці — третій вертикальний зріз авторства
 * структури шаблону (`W5.2`), за зразком `SheetEditor.tsx` (`ФВ-2.1`,
 * `W5.0`) і `ColumnEditor.tsx`.
 */
export function RowEditor({
  draft,
  disabled,
  saving,
  onChange,
  onSubmit,
  onCancel,
  parentRows = [],
}: {
  draft: RowDraft;
  disabled: boolean;
  saving: boolean;
  onChange: (next: RowDraft) => void;
  onSubmit: () => void;
  onCancel: () => void;
  /** Рядки тієї самої таблиці — кандидати в батьківські (B-13); сам рядок відкидається тут. */
  parentRows?: readonly { readonly rowKey: string; readonly label: string | null; readonly parentRowKey?: string | null | undefined }[];
}): JSX.Element {
  const blocker = whyCannotSaveRow(draft);

  // ✎ B-13 (P-1206-FULL-UI-PASS): батьківський рядок — вибір зі списку рядків таблиці, а не вільний текст ключа, який
  // треба було пам'ятати напам'ять. Ключ, якого вже немає серед рядків (старі дані), лишається варіантом — щоб його
  // було видно й можна було зняти.
  // ✎ fx-native-selects-rest AC-2: нащадки рядка теж відкидаються — батько-нащадок дав би цикл.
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
  // Перелік рядків — на клієнті: Enter бере єдиний збіг, Esc повертає пошук до обраного (`useSearchSelect`).
  const parentSearch = useSearchSelect(parentOptions, parentValue);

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

      <Switch
        label={t('rows.readOnly')}
        description={t('rows.readOnlyHint')}
        disabled={disabled}
        checked={draft.isReadOnly}
        onChange={(event) => onChange({ ...draft, isReadOnly: event.currentTarget.checked })}
      />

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

/** Підпис причини, з якої зберегти ще не можна. */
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
