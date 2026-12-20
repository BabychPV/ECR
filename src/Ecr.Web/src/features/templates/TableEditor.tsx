import type { JSX } from 'react';
import { Alert, Button, NumberInput, Select, Stack, TextInput } from '@mantine/core';
import type { TableDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { DialogFooter } from '@/shared/ui/FormModal';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import {
  TableLayoutKinds,
  TableRowModes,
  whyCannotSave,
  type TableBlocker,
  type TableDraft,
} from './table';

/**
 * The table form — the second vertical slice of template structure authoring
 * (`W5.1`), той самий патерн, що й `SheetEditor` (`ФВ-2.1`, W5.0).
 *
 * ⚠ The form decides nothing about the version state. Whether editing is allowed is told by the server
 * (`isEditable` in the version structure), and rejected by the domain (`ECR-TMPL-0409`); here is
 * only `disabled`, so the person does not fill in what will not be saved anyway.
 */
export function TableEditor({
  draft,
  disabled,
  saving,
  onChange,
  onSubmit,
  onCancel,
}: {
  draft: TableDraft;
  disabled: boolean;
  saving: boolean;
  onChange: (next: TableDraft) => void;
  onSubmit: () => void;
  onCancel: () => void;
}): JSX.Element {
  const blocker = whyCannotSave(draft);

  // ⚠ The row ceiling makes sense only where rows are added by the user — the same
  // check as `TableDef.AllowsDynamicRows` on the server. The form does not block
  // saving on it (the server will reject by itself, `ECR-TMPL-0422`), but hides
  // the field where it is not applicable anyway.
  const allowsDynamicRows = draft.rowMode === 'Dynamic' || draft.rowMode === 'Mixed';

  return (
    <Stack gap="sm">
      <TextInput
        label={t('tableDef.code')}
        description={t('tableDef.codeHint')}
        value={draft.code}
        disabled={disabled || !draft.isNew}
        onChange={(event) => onChange({ ...draft, code: event.currentTarget.value })}
      />

      <LocalizedInput
        label={t('tableDef.name')}
        description={t('tableDef.nameHint')}
        value={draft.nameL10n}
        onChange={(nameL10n) => onChange({ ...draft, nameL10n })}
      />

      {/* ✎ B-09 (P-1206-FULL-UI-PASS): Mantine `Select`, like `RowEditor`/`ColumnEditor` next to it, not the native `<select>`. */}
      <Select
        allowDeselect={false}
        label={t('tableDef.layoutKind')}
        description={t('tableDef.layoutKindHint')}
        disabled={disabled}
        data={TableLayoutKinds.map((kind) => ({ value: kind, label: layoutKindLabel(kind) }))}
        value={draft.layoutKind}
        onChange={(value) => {
          if (value !== null) onChange({ ...draft, layoutKind: value as TableDto['layoutKind'] });
        }}
      />

      <Select
        allowDeselect={false}
        label={t('tableDef.rowMode')}
        description={t('tableDef.rowModeHint')}
        disabled={disabled}
        data={TableRowModes.map((mode) => ({ value: mode, label: rowModeLabel(mode) }))}
        value={draft.rowMode}
        onChange={(value) => {
          if (value !== null) onChange({ ...draft, rowMode: value as TableDto['rowMode'] });
        }}
      />

      {allowsDynamicRows && (
        <NumberInput
          label={t('tableDef.maxDynamicRows')}
          description={t('tableDef.maxDynamicRowsHint')}
          disabled={disabled}
          min={1}
          value={draft.maxDynamicRows ?? ''}
          onChange={(value) =>
            onChange({ ...draft, maxDynamicRows: typeof value === 'number' ? value : null })
          }
        />
      )}

      <NumberInput
        label={t('sheets.ordinal')}
        description={t('sheets.ordinalHint')}
        disabled={disabled}
        value={draft.ordinal ?? ''}
        onChange={(value) =>
          onChange({ ...draft, ordinal: typeof value === 'number' ? value : draft.ordinal })
        }
      />

      {blocker !== null && <Alert color="statusWarning">{blockerLabel(blocker)}</Alert>}

      <DialogFooter>
        <Button variant="default" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
        <Button disabled={disabled || blocker !== null} data-dialog-primary loading={saving} onClick={onSubmit}>
          {t('tableDef.save')}
        </Button>
      </DialogFooter>
    </Stack>
  );
}

/**
 * The layout label.
 *
 * ⛔ A `switch` with explicit keys, not an assembled `t(\`tableDef.layout${kind}\`)`:
 * an assembled key is invisible to the catalog guard (`D2-172`).
 */
function layoutKindLabel(kind: TableDto['layoutKind']): string {
  switch (kind) {
    case 'MonthsInColumns':
      return t('tableDef.layoutMonthsInColumns');
    case 'MonthsInRows':
      return t('tableDef.layoutMonthsInRows');
    case 'Static':
      return t('tableDef.layoutStatic');
    case 'PerPeriodInstance':
      return t('tableDef.layoutPerPeriodInstance');
    default:
      return kind;
  }
}

/** The row forming method label; the same reason for the written-out `switch`. */
function rowModeLabel(mode: TableDto['rowMode']): string {
  switch (mode) {
    case 'Fixed':
      return t('tableDef.rowModeFixed');
    case 'Dynamic':
      return t('tableDef.rowModeDynamic');
    case 'Mixed':
      return t('tableDef.rowModeMixed');
    default:
      return mode;
  }
}

/** The label of the reason why saving is not possible yet. */
function blockerLabel(blocker: TableBlocker): string {
  switch (blocker) {
    case 'CodeEmpty':
      return t('tableDef.errCode');
    case 'CodeInvalid':
      return t('tableDef.errCodeInvalid');
    case 'Name':
      return t('tableDef.errName');
    default:
      return blocker;
  }
}
