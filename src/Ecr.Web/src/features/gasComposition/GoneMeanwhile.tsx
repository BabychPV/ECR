import type { JSX } from 'react';
import { Alert } from '@mantine/core';
import { t } from '@/shared/i18n';

/** In a form whose record someone else deleted or renamed (F418): it cannot be saved any more, and what was typed stays to be copied. */
export function GoneMeanwhile({ shown }: { readonly shown: boolean }): JSX.Element | null {
  if (!shown) return null;
  return (
    <Alert color="statusWarning" role="alert" data-testid="gas-gone-meanwhile">
      {t('gasComposition.goneMeanwhile')}
    </Alert>
  );
}
