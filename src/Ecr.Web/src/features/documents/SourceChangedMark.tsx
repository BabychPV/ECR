import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import { periodNameOf } from './documentPeriod';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import { toneFills } from '@/shared/ui/StatusBadge';

interface SourceChangedMarkProps {
  /** Approved periods of the document (`yyyyMM`) whose source changed after approval (`sourceChangedPeriods`). */
  readonly periods: readonly number[];
  /** `PeriodKind` of the project of the document. */
  readonly kind?: string | null | undefined;
}

/**
 * ✎ F5-R (D-570, human decision P-1122-4: "yes, mark it so the user sees this"): a list row mark — the source document
 * (HSE400 composition) changed AFTER the month was approved, and the cascade does not rewrite an approved month, so the numbers may be
 * stale. The explanation and action are in the tooltip (review / return to work / recalculate "with approved", B80 N5).
 *
 * ⚠ The same form as `LateEditsMark`: `<Hint focusable>` (keyboard, touch, screen reader), the label carries the meaning, the
 * "attention" color from `toneFills` is the second carrier (`FR-14.18`).
 */
export function SourceChangedMark({ periods, kind }: SourceChangedMarkProps): JSX.Element | null {
  if (periods.length === 0) return null;
  const fill = toneFills.warning;
  const months = periods.map((period) => periodNameOf(period, kind)).join(', ');

  return (
    <Hint label={t('documents.sourceChangedHint', { months })} focusable>
      <Badge
        size="sm"
        miw="fit-content"
        variant="transparent"
        c={fill.text}
        styles={{ root: { textTransform: 'none', letterSpacing: 'normal', fontWeight: 500, paddingInline: 0 } }}
        data-source-changed="true"
        data-periods={periods.join(',')}
      >
        {t('documents.sourceChanged')}
      </Badge>
    </Hint>
  );
}
