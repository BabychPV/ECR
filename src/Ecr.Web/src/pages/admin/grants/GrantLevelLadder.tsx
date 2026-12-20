import type { JSX } from 'react';
import { GrantLevels, grantLevelLabel } from '@/pages/admin/grants/grantLabels';
import { t } from '@/shared/i18n';
import '@/features/security/securityRoles.css';

/**
 * Grant level scale (UI-37, mockup `screens-ops.js` `ladder()` / `.ops-ladder`):
 * N ticks, as many enabled as the level, and the level word next to it.
 *
 * ⚠ There are five ticks, not four as in the mockup: in the mockup the levels are Read · Write ·
 * Approve · Manage, while the server also knows `Submit` between Write and Approve
 * (`GrantLevel` in `Enums.cs`). The scale follows the data, not the picture.
 *
 * ⚠ A deny (`isDeny`) — the same scale in red and with the word «Deny» next to it:
 * a deny overrides any permission (FV-6.6), and a person must see that this
 * level is NOT opened but closed.
 *
 * ⛔ The ticks are `aria-hidden`: a screen reader hears the level word, not «five empty
 * elements». The level explanation — in `title` (hover).
 */
export function GrantLevelLadder({
  level,
  deny = false,
  withLabel = true,
}: {
  readonly level: string;
  readonly deny?: boolean;
  /** `false` — ticks only: the level word already stands next to it in the select field. */
  readonly withLabel?: boolean;
}): JSX.Element {
  const index = GrantLevels.indexOf(level as (typeof GrantLevels)[number]);
  const hint = levelHint(level);

  return (
    <span className="ecr-ladder" data-level={level} data-deny={deny ? '' : undefined} title={hint}>
      <span className="ecr-ladder-ld" aria-hidden="true">
        {GrantLevels.map((step, i) => (
          <i key={step} data-on={i <= index ? '' : undefined} />
        ))}
      </span>
      {withLabel && grantLevelLabel(level)}
      {withLabel && deny && ` · ${t('grants.deny')}`}
    </span>
  );
}

/** What the level grants — in one sentence (mockup `LEVEL_TEXT`). An unknown level — without explanation. */
export function levelHint(level: string): string | undefined {
  switch (level) {
    case 'Read':
      return t('grants.levelHint.Read');
    case 'Write':
      return t('grants.levelHint.Write');
    case 'Submit':
      return t('grants.levelHint.Submit');
    case 'Approve':
      return t('grants.levelHint.Approve');
    case 'Manage':
      return t('grants.levelHint.Manage');
    default:
      return undefined;
  }
}
