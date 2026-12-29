import { useState, type JSX } from 'react';
import { Button, Group, Modal, Stack, Text, Textarea } from '@mantine/core';
import { t } from '@/shared/i18n';
import { normalizeOverrideReason, OverrideReasonMaxLength } from './formulaOverride';
import type { OverrideKind } from './piCells';

/**
 * ✎ D-461: the reason for a "manual value instead of a formula" is mandatory (human decision 30.10).
 *
 * ⚠ Closing without "Save" (the X, `Esc`, a click outside, "Cancel") is a CANCELLATION: the value will not go into the cell
 * (`onBeforeEdit` blocked it synchronously, like the confirmation dialog `FR-2.16`).
 *
 * ⚠ "Save" is disabled until the reason passes the same check as on the server (`normalizeOverrideReason`):
 * an empty, too long or control-character reason would give `422` after the dialog is already closed.
 *
 * ⛔ A lazy module (`D-132`): the grid pulls its `import()` only when the dialog is actually opened.
 */
export interface FormulaOverrideReasonDialogProps {
  /** How many cells will get a manual value with this reason (1 - a single edit). */
  readonly count: number;
  /** The reason with which to open the field (the existing reason of a manual cell), or `''`. */
  readonly initialReason: string;
  /** ✎ D-603: what the manual value replaces - a formula, a PI value or both (wording of the title and text). */
  readonly kind?: OverrideKind;
  readonly onSave: (reason: string) => void;
  readonly onCancel: () => void;
}

export default function FormulaOverrideReasonDialog({
  count,
  initialReason,
  kind = 'Formula',
  onSave,
  onCancel,
}: FormulaOverrideReasonDialogProps): JSX.Element {
  const [raw, setRaw] = useState(initialReason);
  const reason = normalizeOverrideReason(raw);
  const tooLong = raw.trim().length > OverrideReasonMaxLength;

  const save = (): void => {
    if (reason !== null) onSave(reason);
  };

  return (
    <Modal opened onClose={onCancel} title={titleOf(kind)} data-formula-override-dialog data-override-kind={kind}>
      <Stack gap="sm">
        <Text size="sm">{bodyOf(kind, count)}</Text>
        <Textarea
          label={t('grid.formulaOverride.reasonLabel')}
          description={t('grid.formulaOverride.reasonHint', { max: OverrideReasonMaxLength })}
          required
          autoFocus
          autosize
          minRows={2}
          maxRows={6}
          value={raw}
          maxLength={OverrideReasonMaxLength + 100}
          error={tooLong ? t('grid.formulaOverride.reasonTooLong', { max: OverrideReasonMaxLength }) : undefined}
          onChange={(event) => setRaw(event.currentTarget.value)}
          onKeyDown={(event) => {
            // Ctrl+Enter - save (Enter stays a line break: the reason can span several lines).
            if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
              event.preventDefault();
              save();
            }
          }}
          data-formula-override-reason
        />
        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={onCancel}>
            {t('grid.confirmCancel')}
          </Button>
          <Button onClick={save} disabled={reason === null} data-formula-override-save>
            {t('grid.formulaOverride.save')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

/** ✎ D-603: the title by what was replaced (each key as a literal for the catalog guard). */
function titleOf(kind: OverrideKind): string {
  if (kind === 'Pi') return t('grid.pi.dialogTitle');
  if (kind === 'Mixed') return t('grid.pi.dialogTitleMixed');
  if (kind === 'None') return t('grid.typed.dialogTitle');

  return t('grid.formulaOverride.dialogTitle');
}

function bodyOf(kind: OverrideKind, count: number): string {
  if (kind === 'Pi') return count > 1 ? t('grid.pi.dialogBodyMany', { count }) : t('grid.pi.dialogBody');
  if (kind === 'Mixed') return t('grid.pi.dialogBodyMixed', { count });
  if (kind === 'None') return t('grid.typed.dialogBody');

  return count > 1 ? t('grid.formulaOverride.dialogBodyMany', { count }) : t('grid.formulaOverride.dialogBody');
}
