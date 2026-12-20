import type { JSX } from 'react';
import { Alert, Button, Checkbox, NumberInput, Stack, Switch, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { DialogFooter } from '@/shared/ui/FormModal';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import { type SheetBlocker, type SheetDraft, whyCannotSave } from './sheet';

/**
 * The sheet form — the first vertical slice of template structure authoring
 * (`ФВ-2.1`).
 *
 * ⛔ Before this slice `SheetDef` was created only by the offline test data
 * generator (`Ecr.DataGen`): in the web UI there was no way to create a
 * sheet, let alone a table, column or row.
 *
 * ⚠ The form decides nothing about the version state. Whether editing is allowed is told by the server
 * (`isEditable` in the version structure), and rejected by the domain (`ECR-TMPL-0409`); here is
 * only `disabled`, so the person does not fill in what will not be saved anyway.
 */
export function SheetEditor({
  draft,
  disabled,
  saving,
  onChange,
  onSubmit,
  onCancel,
}: {
  draft: SheetDraft;
  disabled: boolean;
  saving: boolean;
  onChange: (next: SheetDraft) => void;
  onSubmit: () => void;
  onCancel: () => void;
}): JSX.Element {
  const blocker = whyCannotSave(draft);

  return (
    <Stack gap="sm">
      <TextInput
        label={t('sheets.code')}
        description={t('sheets.codeHint')}
        value={draft.code}
        disabled={disabled || !draft.isNew}
        onChange={(event) => onChange({ ...draft, code: event.currentTarget.value })}
      />

      <LocalizedInput
        label={t('sheets.name')}
        description={t('sheets.nameHint')}
        value={draft.nameL10n}
        onChange={(nameL10n) => onChange({ ...draft, nameL10n })}
      />

      <TextInput
        label={t('sheets.group')}
        description={t('sheets.groupHint')}
        disabled={disabled}
        value={draft.sheetGroup}
        onChange={(event) => onChange({ ...draft, sheetGroup: event.currentTarget.value })}
      />

      <NumberInput
        label={t('sheets.ordinal')}
        description={t('sheets.ordinalHint')}
        disabled={disabled}
        value={draft.ordinal ?? ''}
        onChange={(value) =>
          onChange({ ...draft, ordinal: typeof value === 'number' ? value : draft.ordinal })
        }
      />

      <Switch
        label={t('sheets.mandatory')}
        description={t('sheets.mandatoryHint')}
        disabled={disabled}
        checked={draft.isMandatory}
        onChange={(event) => onChange({ ...draft, isMandatory: event.currentTarget.checked })}
      />

      <Switch
        label={t('sheets.visible')}
        description={t('sheets.visibleHint')}
        disabled={disabled}
        checked={draft.isVisible}
        onChange={(event) => onChange({ ...draft, isVisible: event.currentTarget.checked })}
      />

      <Checkbox
        label={t('sheets.copyable')}
        description={t('sheets.copyableHint')}
        disabled={disabled}
        checked={draft.isCopyable}
        onChange={(event) => onChange({ ...draft, isCopyable: event.currentTarget.checked })}
      />

      {blocker !== null && <Alert color="statusWarning">{blockerLabel(blocker)}</Alert>}

      <DialogFooter>
        <Button variant="default" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
        <Button disabled={disabled || blocker !== null} data-dialog-primary loading={saving} onClick={onSubmit}>
          {t('sheets.save')}
        </Button>
      </DialogFooter>
    </Stack>
  );
}

/** The label of the reason why saving is not possible yet. */
function blockerLabel(blocker: SheetBlocker): string {
  switch (blocker) {
    case 'CodeEmpty':
      return t('sheets.errCode');
    case 'CodeInvalid':
      return t('sheets.errCodeInvalid');
    case 'Name':
      return t('sheets.errName');
    default:
      return blocker;
  }
}
