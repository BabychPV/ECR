import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { isTruncated, type ReadList } from './truncatedOption';

/**
 * "Showing first N; there is more" under a list that `fetchAllPages` read only up to the safety limit (PSS-19c, review L4).
 *
 * ⚠ The safety limit is 10 000 records, so at current volumes the note is never visible; but a list that silently got truncated
 * is exactly the defect PSS-19c closes, and it must not come back at the safety-limit boundary. For dropdown lists —
 * `truncatedOption` (`./truncatedOption`).
 */
export function TruncatedListNote({ list }: { readonly list: ReadList | undefined }): JSX.Element | null {
  if (!isTruncated(list)) return null;

  return (
    <Text size="xs" c="dimmed" role="note" data-truncated-list="">
      {t('common.shownSoFar', { shown: formatNumber(list.items.length) })}
    </Text>
  );
}
