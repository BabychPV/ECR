import type { JSX } from 'react';
import { Alert, Text } from '@mantine/core';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { rightsText, standInDay } from './model';

/**
 * In a document of the owner: in whose place the reader works, until when and what they may do.
 *
 * An approved sheet cannot be returned for editing in place of the owner without the right to approve. The action is then absent, so the banner
 * says why and who can do it.
 */
export function StandInDocumentBanner({
  inPlaceOf,
  approvedClosed,
}: {
  readonly inPlaceOf: components['schemas']['DocumentInPlaceOf'];
  /** The open sheet is approved, and the reader has no action for returning it. */
  readonly approvedClosed: boolean;
}): JSX.Element {
  return (
    <Alert
      color="brand"
      variant="light"
      title={t('standIn.documentBanner.title', { owner: inPlaceOf.ownerDisplayName, last: standInDay(inPlaceOf.lastDay) })}
      data-testid="stand-in-document-banner"
    >
      <Text size="sm">
        {rightsText(inPlaceOf.mayApprove)} {t('standIn.documentBanner.history')}
      </Text>
      {approvedClosed && !inPlaceOf.mayApprove ? (
        <Text size="sm" data-testid="stand-in-approved-closed">
          {t('standIn.documentBanner.approved', { owner: inPlaceOf.ownerDisplayName })}
        </Text>
      ) : null}
    </Alert>
  );
}
