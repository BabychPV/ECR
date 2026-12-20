import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import type { MappedFieldPreview, MappingPreview } from '@/api/types';
import { toneFills } from '@/shared/ui/StatusBadge';
import { t } from '@/shared/i18n';

/**
 * A paused mapping in the view (`BE-27`).
 *
 * ⛔ The server returns paused mappings in `fields` too (`isActive: false`), but
 * computes row addresses and `unmappedSourceFields` **only for active ones**:
 * a paused one writes no values. The client must follow the same rule,
 * otherwise the screen would show the mapping as active or count as a gap what the person
 * switched off deliberately.
 *
 * ⚠ A paused mapping is NOT a gap, even with `NoData`: a pause is a human
 * decision, like `RawOnly` (`D-118`), not a defect to be searched for.
 */

/** Active mappings — only they put values into the document. */
function activeFields(fields: readonly MappedFieldPreview[]): MappedFieldPreview[] {
  return fields.filter((field) => field.isActive);
}

/** Mapping counters by the same rule as the server. */
export function mappingCounts(fields: readonly MappedFieldPreview[]): {
  active: number;
  paused: number;
} {
  const active = activeFields(fields).length;

  return { active, paused: fields.length - active };
}

/**
 * A view in which only active mappings are kept for gaps.
 *
 * ⚠ `unmappedSourceFields` is not touched: a field that has only a paused
 * mapping the server has already put into "goes nowhere", and the client has no right to consider
 * it covered merely because a record exists in `fields`.
 */
export function gapsView(preview: MappingPreview): MappingPreview {
  return { ...preview, fields: activeFields(preview.fields) };
}

/**
 * The "paused" marker.
 *
 * ⚠ Local, not `StatusBadge`: the set has no variant for a mapping. The tone
 * is taken from the same token table (`toneFills.muted`), so the contrast
 * is measured, not picked here.
 */
export function PausedBadge(): JSX.Element {
  return (
    <Badge
      size="sm"
      miw="fit-content"
      variant="default"
      bg={toneFills.muted.bg}
      c={toneFills.muted.text}
      data-mapping-paused="true"
    >
      {t('mapping.paused')}
    </Badge>
  );
}
