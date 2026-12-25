import type { JSX } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { getRetiredFieldReads, retiredFieldReadsKey } from './api';
import { retiredAdvice } from './retiredReadIssues';

/** Said before a month is given back; nothing when its calculations read no retired field. */
export default function RetiredReadsNotice({ documentId, periodKey }: { documentId: number; periodKey: number }): JSX.Element | null {
  const { data } = useQuery({
    queryKey: retiredFieldReadsKey(documentId, periodKey, false),
    queryFn: () => getRetiredFieldReads(documentId, periodKey, false),
    retry: false,
  });
  if (data === undefined || !Array.isArray(data.items) || data.items.length === 0) return null;

  const names = [...new Set(data.items.map((read) => localized(read.fieldName)))];
  const first = `${names.slice(0, 3).join(', ')}${names.length > 3 ? ', …' : ''}`;

  return (
    <Text size="sm" c="statusWarning" data-testid="reopen-retired-reads">
      {`${t('workflow.reopenRetired', { count: names.length, names: first })} ${retiredAdvice(data)}`}
    </Text>
  );
}
