import type { JSX } from 'react';
import type { PermitTypeColumn } from '@/features/permits/api/types';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import type { UnitOption } from './names';
import { MonthGroupCode, buildMonthColumns } from './ops';

/**
 * The «Add 12 month columns?» confirmation (mockup `add-series`; Permits, PM-08c).
 *
 * Twelve numeric columns January…December in the «Estimated volume by month» group with one
 * unit. A confirmation, not a form: everything is decided in advance, the person only agrees.
 *
 * ⚠ `unit === null` — the reference has no series unit (`thousand_m3`): then the dialog honestly says that the
 * unit must be chosen for the group after adding, rather than substituting the first one that comes.
 */
export interface AddSeriesConfirmProps {
  readonly opened: boolean;
  readonly tableCode: string;

  /** Codes of the table columns that already exist. */
  readonly existingCodes: readonly string[];

  /** Series unit or `null` if it is absent from the reference. */
  readonly unit: UnitOption | null;
  readonly onApply: (columns: PermitTypeColumn[]) => void;
  readonly onClose: () => void;
}

export function AddSeriesConfirm({
  opened,
  tableCode,
  existingCodes,
  unit,
  onApply,
  onClose,
}: AddSeriesConfirmProps): JSX.Element {
  const group = MonthGroupCode.replace(/_/g, ' ');

  return (
    <ConfirmModal
      opened={opened}
      title={t('permits.editor.dialogs.addSeries.title')}
      verb={t('permits.editor.dialogs.addSeries.verb')}
      danger={false}
      consequences={[
        t('permits.editor.dialogs.addSeries.months', { group }),
        {
          text:
            unit === null
              ? t('permits.editor.dialogs.addSeries.noUnit')
              : t('permits.editor.dialogs.addSeries.unit', { unit: unit.label }),
          note: true,
        },
        { text: t('permits.editor.dialogs.addSeries.checkHint'), note: true },
      ]}
      onConfirm={() => {
        onApply(
          buildMonthColumns({
            unitId: unit?.id ?? null,
            group: MonthGroupCode,
            existingCodes,
            startOrder: existingCodes.length + 1,
          }),
        );
        onClose();
      }}
      onClose={onClose}
      // ⚠ The table is in the context heading text, not in the button name: the verb stays short.
      text={t('permits.editor.dialogs.addSeries.table', { table: tableCode })}
    />
  );
}
