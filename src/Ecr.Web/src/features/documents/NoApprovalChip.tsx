import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import { StatusBadge, badgeLook } from '@/shared/ui/StatusBadge';
import { t } from '@/shared/i18n';

/** /** ✎ B147: the document state "no approval" (`documentState` / `periodStates[].state` / the `state` filter). */
export const NoApprovalState = 'NoApproval';

/**
 * "No approval" marker (B143, B75): the template works without submission and approval, so the sheet state
 * (Draft/Submitted/…) means nothing here — values are available to reporting right after saving, rows are
 * protected by row locks (explained in the hint).
 *
 * ⛔ A custom badge, not `StatusBadge`: "no approval" is not a server sheet state, and the closed
 * `kind × state` table (`shared/ui/**`) has no row for it; an unknown state is drawn there as "attention". The look is the same
 * neutral-tone tokens (`badgeLook`) as the state chip it replaces (the same technique —
 * `AssignmentBadge`, `PermitStateBadge`). The meaning is carried by the word; the dash is decorative.
 *
 * ✎ B147: extracted from `DocumentProgress` — the same badge is shown by the board and the list quick view.
 */
export function NoApprovalChip(): JSX.Element {
  const look = badgeLook('neutral');

  return (
    <Badge
      size="sm"
      variant="transparent"
      miw="fit-content"
      radius="xs"
      c={look.text}
      bg={look.bg}
      leftSection={
        <svg
          width={12}
          height={12}
          viewBox="0 0 24 24"
          fill="none"
          stroke={look.icon}
          strokeWidth={2}
          strokeLinecap="round"
          aria-hidden="true"
          focusable="false"
          style={{ flex: 'none', display: 'block' }}
        >
          <path d="M5 12h14" />
        </svg>
      }
      styles={{
        root: {
          height: 20,
          paddingInline: '4px var(--mantine-spacing-xs)',
          border: `1px solid ${look.border}`,
          textTransform: 'none',
          letterSpacing: 'normal',
          fontWeight: 500,
          fontSize: 'var(--mantine-font-size-xs)',
          gap: 4,
        },
        section: { marginInlineEnd: 0 },
      }}
      style={{ width: 'max-content' }}
      title={t('workflow.noApprovalHint')}
      data-testid="document-no-approval"
      data-status-tone="neutral"
    >
      {t('workflow.noApproval')}
    </Badge>
  );
}

/**
 * ✎ B147: the DOCUMENT state in the list (board, quick view): "no approval" — `NoApprovalChip`, the rest —
 * `StatusBadge kind="sheet"` as before.
 */
export function DocumentStateBadge({ state, quiet = false }: { readonly state: string; readonly quiet?: boolean }): JSX.Element {
  return state === NoApprovalState ? <NoApprovalChip /> : <StatusBadge kind="sheet" state={state} quiet={quiet} />;
}
