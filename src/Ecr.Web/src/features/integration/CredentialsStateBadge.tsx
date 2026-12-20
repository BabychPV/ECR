import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import { t } from '@/shared/i18n';
import { badgeLook } from '@/shared/ui/StatusBadge';
import type { DataSource } from './dataSourceApi';

/** Key of the full state text; `null` — the credentials are fine. */
export function credentialsStateKeyOf(source: Pick<DataSource, 'credentialsState'>): string | null {
  if (source.credentialsState === 'Rejected') return 'sources.credentialsRejected';
  if (source.credentialsState === 'Unreadable') return 'sources.credentialsUnreadable';

  return null;
}

/**
 * The "sign-in rejected / password is not read" badge (P-1126-SRCCRED). Colours — only `badgeLook` tokens through
 * Mantine properties. The full text is in `title` and in the label for the screen reader; the visible label is short.
 * `null` when the state is fine.
 */
export function CredentialsStateBadge({ source }: { readonly source: DataSource }): JSX.Element | null {
  const key = credentialsStateKeyOf(source);
  if (key === null) return null;

  const rejected = source.credentialsState === 'Rejected';
  const look = badgeLook(rejected ? 'danger' : 'warning');
  // ⚠ Keys are conditional expressions over LITERALS: the catalog guard (EndpointCoverageTests) sees them from the text.
  const full = t(rejected ? 'sources.credentialsRejected' : 'sources.credentialsUnreadable');
  const short = t(rejected ? 'sources.credentialsRejectedBadge' : 'sources.credentialsUnreadableBadge');

  return (
    <Badge
      size="sm"
      variant="transparent"
      miw="fit-content"
      radius="xs"
      c={look.text}
      bg={look.bg}
      bd={`1px solid ${look.border}`}
      title={full}
      aria-label={`${short}: ${full}`}
      data-credentials-state-badge={source.credentialsState}
    >
      {short}
    </Badge>
  );
}
