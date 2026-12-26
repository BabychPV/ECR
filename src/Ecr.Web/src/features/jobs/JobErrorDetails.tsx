import type { JSX } from 'react';
import { Text } from '@mantine/core';
import type { JobStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { TechnicalDetails } from '@/shared/ui/ErrorAlert';

/**
 * The whole reason of a failed job when the short one had to leave entries of a list out ("… (+15)"): the person has to act on every
 * one of them. A reader who does not see everything in the document gets a sentence instead of the list.
 */
export function JobErrorDetails({ status }: { readonly status: JobStatus }): JSX.Element | null {
  if (status.errorDetailsWithheld === true) {
    return (
      <Text size="xs" data-job-error-details="withheld">
        {t('jobs.errorDetailsWithheld')}
      </Text>
    );
  }

  const details = status.errorDetails ?? '';

  return details === '' ? null : <TechnicalDetails label={t('jobs.errorDetails')}>{details}</TechnicalDetails>;
}
