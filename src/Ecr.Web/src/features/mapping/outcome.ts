import type { MappingOutcome } from '@/api/types';
import { t } from '@/shared/i18n';

/**
 * The mapping state label.
 *
 * ⛔ A `switch` with explicit keys, not `t(\`mapping.outcome.${outcome}\`)`.
 * A composed key is invisible to the "every string the client asks for is in the
 * catalog" guard - i.e. a new kind of gap would silently appear on screen as
 * `⟦mapping.…⟧`. Here it will not compile at all: TypeScript requires handling
 * every case of the list.
 */
export function outcomeLabel(outcome: MappingOutcome): string {
  switch (outcome) {
    case 'Materialized':
      return t('mapping.materialized');
    case 'RawOnly':
      return t('mapping.rawOnly');
    case 'Unmapped':
      return t('mapping.unmappedRow');
    case 'TargetMissing':
      return t('mapping.targetMissing');
    case 'NoData':
      return t('mapping.noData');
    default:
      return outcome;
  }
}

/**
 * The state colour.
 *
 * ⚠ `RawOnly` is grey, not yellow: it is a person's deliberate choice (`D-118`), and
 * warning about it would train people not to read warnings.
 */
export function outcomeColor(outcome: MappingOutcome): string {
  switch (outcome) {
    case 'Materialized':
      return 'green';
    case 'RawOnly':
      return 'gray';
    default:
      return 'statusError';
  }
}
