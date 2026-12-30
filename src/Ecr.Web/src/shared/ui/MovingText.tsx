import type { JSX } from 'react';
import { t } from '@/shared/i18n';
import { useShownSince } from './failedRead';

/** F380: what is true at this place while the project is being moved: nothing has been read yet, or what is shown is from before the move. */
export function MovingText({ error }: { readonly error: unknown }): JSX.Element {
  const kept = useShownSince(error) !== null;

  return <>{kept ? t('common.projectMovingKept') : t('common.projectMoving')}</>;
}
