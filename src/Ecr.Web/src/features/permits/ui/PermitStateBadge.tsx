// Consumer: PM-07 (permit pages: row form, paste from Excel, wide table).
import type { CSSProperties, JSX } from 'react';
import { Badge } from '@mantine/core';
import { badgeLook } from '@/shared/ui/StatusBadge';
import { permitStateLabel, permitStateTone } from '../shell/permitStatus';

/**
 * Permit state badge (Draft / Active / Expired). The look is the same as in `StatusBadge`
 * (tone tokens through `badgeLook`), the label is its own (`permitStatus.ts` explains why not
 * `StatusBadge kind="version"`). The label is a word, not only a color (`FR-14.18`).
 */
export function PermitStateBadge({ state }: { readonly state: string }): JSX.Element {
  const tone = permitStateTone(state);
  const look = badgeLook(tone);

  return (
    <Badge
      size="sm"
      variant="transparent"
      miw="fit-content"
      radius="xs"
      c={look.text}
      bg={look.bg}
      styles={{
        root: {
          height: 20,
          paddingInline: 'var(--mantine-spacing-xs)',
          border: `1px solid ${look.border}`,
          textTransform: 'none',
          letterSpacing: 'normal',
          fontWeight: 500,
          fontSize: 'var(--mantine-font-size-xs)',
        },
      }}
      style={{ width: 'max-content' } as CSSProperties}
      data-permit-state={state}
      data-status-tone={tone}
    >
      {permitStateLabel(state)}
    </Badge>
  );
}
