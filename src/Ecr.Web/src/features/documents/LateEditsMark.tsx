import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import { toneFills } from '@/shared/ui/StatusBadge';

/**
 * The "there were late edits" mark in the list row (`BE-09b`, `hasLateEdits`).
 *
 * ⚠ The explanation is via `<Hint focusable>`, not `title`: `title` is unreachable from the
 * keyboard and by touch. The badge itself is not focusable, so `focusable` puts it
 * in the tab order; the explanation reaches the screen reader too (`aria-describedby`).
 * The label stays the carrier of meaning, colour is only the second carrier (`ФВ-14.18`).
 *
 * ⚠ The `warning` tone and the "text on background" pair come from `toneFills`, the same table as in
 * `<StatusBadge>`: this pair has already been contrast-measured in both themes.
 */
export function LateEditsMark(): JSX.Element {
  const fill = toneFills.warning;

  return (
    <Hint label={t('documents.lateEditsHint')} focusable>
      {/* ✎ `UI-19`: per the mockup — a word in the "attention" colour next to the time
          (`.work-late`), not a boxed capital badge. */}
      <Badge
        size="sm"
        miw="fit-content"
        variant="transparent"
        c={fill.text}
        styles={{ root: { textTransform: 'none', letterSpacing: 'normal', fontWeight: 500, paddingInline: 0 } }}
        data-late-edits="true"
      >
        {t('documents.lateEdits')}
      </Badge>
    </Hint>
  );
}
