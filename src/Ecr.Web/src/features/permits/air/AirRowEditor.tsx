import { useState, type JSX } from 'react';
import { Button, Group, Modal, Stack, TextInput } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ReadersQuestionAlert } from '@/features/registries/readers/ReadersQuestionAlert';
import { useSaveWithReaders } from '@/features/registries/readers/useSaveWithReaders';
import { serverMessage } from '@/features/registries/rc816/serverMessage';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { DecimalInput } from '@/shared/ui/DecimalInput';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showErrorText } from '@/shared/ui/notify';
import { changedValues, type EditField } from './airCardModel';
import { useSaveAirRow } from './useAirLimits';

/** The row the form edits: table (registry), id, version and initial values as text. */
export interface AirEditTarget {
  readonly title: string;
  readonly registryCode: string;
  readonly id: number;
  readonly version: string | null;
  readonly fields: readonly EditField[];
  readonly initial: Readonly<Record<string, string>>;
}

/**
 * P1 07.11: the edit form of one row of the «Sources & parameters» card (a source or a substance) — all editable fields
 * (built-in and added columns), typed: number — `NumberInput`, text — `TextInput`, date — `TextInput type="date"`.
 * Writes with the registry's general batch write with the row version; a row refusal (`entryChanged` — the row was changed by someone else) —
 * the server text in the banner, the card is reread (`useSaveAirRow`).
 */
export function AirRowEditor({
  target,
  permitId,
  onClose,
}: {
  readonly target: AirEditTarget;
  readonly permitId: number;
  readonly onClose: () => void;
}): JSX.Element {
  const [draft, setDraft] = useState<Readonly<Record<string, string>>>(target.initial);
  const [rowErrors, setRowErrors] = useState<readonly string[]>([]);
  const save = useSaveAirRow(permitId);
  const values = changedValues(target.fields, target.initial, draft);
  // F246: before a changed value is saved - which formulas and scripts read it.
  const checked = useSaveWithReaders(target.registryCode, Object.keys(values), !save.isPending, () => write());
  const saving = usePendingLoading(save.isPending || checked.asking);
  const set = (code: string, value: string): void => setDraft((current) => ({ ...current, [code]: value }));

  const submit = (): void => {
    // ⛔ B149 (KIT §6.9): the spinner turns on only after 100 ms — the second submit sent a second write of the row.
    if (save.isPending) return;
    if (Object.keys(values).length === 0) {
      onClose();
      return;
    }

    checked.request();
  };

  const write = (): void => {
    setRowErrors([]);
    save.mutate(
      { registryCode: target.registryCode, id: target.id, version: target.version, values },
      {
        onSuccess: (result) => {
          if (result.applied) {
            onClose();
            return;
          }

          const found = result.rows.flatMap((row) => row.errors);
          const errors = found.map((error) => serverMessage(error.messageKey, error.params));
          // Someone else changed the row: this form holds the old version, so saving again would be refused again. Close it
          // with the server's text; the card has been re-read, and opening the row again takes the fresh version.
          if (found.some((error) => error.messageKey.endsWith('.entryChanged'))) {
            showErrorText(errors.join(' '));
            onClose();
            return;
          }

          setRowErrors(errors.length > 0 ? errors : [t('permits.air.edit.notSaved')]);
        },
      },
    );
  };

  return (
    <Modal opened onClose={onClose} title={target.title} size="lg">
      <form
        onSubmit={(event) => {
          event.preventDefault();
          submit();
        }}
      >
        <Stack gap="sm">
          {rowErrors.length > 0 && (
            <Banner
              tone="danger"
              title={t('permits.air.edit.notSaved')}
              text={
                <>
                  {rowErrors.map((message, index) => (
                    <span key={index} className="pa-edit-error">
                      {message}
                    </span>
                  ))}
                </>
              }
            />
          )}
          {save.error !== null && <ErrorAlert error={save.error} />}
          <div className="pa-edit-grid">
            {target.fields.map((field) =>
              field.kind === 'number' ? (
                <DecimalInput
                  key={field.code}
                  label={field.label}
                  value={draft[field.code] ?? ''}
                  onValueChange={(value) => set(field.code, value)}
                  data-field={field.code}
                />
              ) : (
                <TextInput
                  key={field.code}
                  label={field.label}
                  type={field.kind === 'date' ? 'date' : 'text'}
                  value={draft[field.code] ?? ''}
                  onChange={(event) => set(field.code, event.currentTarget.value)}
                  data-field={field.code}
                />
              ),
            )}
          </div>
          <ReadersQuestionAlert question={checked.question} />
          <Group justify="flex-end">
            <Button variant="default" onClick={onClose}>
              {t('common.cancel')}
            </Button>
            <Button type="submit" loading={saving}>
              {t('common.save')}
            </Button>
          </Group>
        </Stack>
      </form>
    </Modal>
  );
}
