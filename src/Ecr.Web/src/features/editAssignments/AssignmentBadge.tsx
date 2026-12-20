import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import { t } from '@/shared/i18n';
import { badgeLook, type StatusTone } from '@/shared/ui/StatusBadge';

/**
 * Status of a handover / executor.
 *
 * ⛔ Own badge, not `StatusBadge`: the `kind × state` table there is closed and in `shared/ui/**`
 * (EA-5a does not touch shared things). The look — the same `badgeLook` tokens. The status is named with a WORD and
 * a shape icon (`aria-hidden`), not only a colour. Green is not used (KIT §1.3):
 * «Validated» is neutral, «Filled» — `info` (waits for the owner's action), «Returned» — `warning`.
 */
const Tone: Readonly<Record<string, StatusTone>> = {
  Open: 'muted',
  Assigned: 'neutral',
  InProgress: 'neutral',
  Filled: 'info',
  Validated: 'neutral',
  Returned: 'warning',
};

const Glyph: Readonly<Record<string, string>> = {
  Open: '○',
  Assigned: '◔',
  InProgress: '◑',
  Filled: '●',
  Validated: '✓',
  Returned: '↩',
};

function label(state: string): string | null {
  switch (state) {
    case 'Open':
      return t('editAssign.status.Open');
    case 'Assigned':
      return t('editAssign.status.Assigned');
    case 'InProgress':
      return t('editAssign.status.InProgress');
    case 'Filled':
      return t('editAssign.status.Filled');
    case 'Validated':
      return t('editAssign.status.Validated');
    case 'Returned':
      return t('editAssign.status.Returned');
    default:
      return null;
  }
}

export function AssignmentBadge({ state }: { readonly state: string }): JSX.Element {
  const known = Tone[state] !== undefined;
  // Unknown server state — «attention» with the raw code, as in `StatusBadge`: it does not silently become grey.
  const tone: StatusTone = known ? (Tone[state] as StatusTone) : 'warning';
  const look = badgeLook(tone);

  return (
    <Badge
      size="sm"
      variant="transparent"
      radius="xs"
      c={look.text}
      bg={look.bg}
      leftSection={<span aria-hidden="true">{Glyph[state] ?? '!'}</span>}
      styles={{
        root: {
          height: 20,
          border: `1px solid ${look.border}`,
          textTransform: 'none',
          letterSpacing: 'normal',
          fontWeight: 500,
          fontSize: 'var(--mantine-font-size-xs)',
          width: 'max-content',
        },
        section: { color: look.icon },
      }}
      data-assignment-status={state}
    >
      {label(state) ?? state}
    </Badge>
  );
}
