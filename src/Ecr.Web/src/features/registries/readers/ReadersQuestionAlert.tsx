import { Suspense, type JSX } from 'react';
import { Button } from '@mantine/core';
import { t } from '@/shared/i18n';
import { PartNotLoadedAlert, lazyPart, type NotLoadedProps } from '@/shared/ui/lazyPart';
import type { ReadersQuestion } from './useSaveWithReaders';

/**
 * ⛔ The list was not loaded: nothing is saved and the form stays as it is. No «Save anyway» here: a save by a person who has not seen who reads the
 * value is what the question is there to prevent.
 */
function ReadersNotLoaded({ onRetry, part }: NotLoadedProps<{ readonly question: ReadersQuestion }>): JSX.Element {
  return (
    <PartNotLoadedAlert title={t('registries.readers.notLoadedTitle')} text={t('registries.readers.notLoaded')} onRetry={onRetry}>
      <Button variant="default" onClick={part.question.onKeepEditing}>{t('registries.readers.keepEditing')}</Button>
    </PartNotLoadedAlert>
  );
}

/** F158: the question is rare, so it is not in the chunk of the route (`D-132`). */
const ValueReadersAlert = lazyPart(async () => ({ default: (await import('./ValueReadersAlert')).ValueReadersAlert }), ReadersNotLoaded);

/** The place of the question of `useSaveWithReaders`: nothing while nothing is asked. */
export function ReadersQuestionAlert({ question }: { readonly question: ReadersQuestion | null }): JSX.Element | null {
  return question === null ? null : (
    <Suspense fallback={null}>
      <ValueReadersAlert question={question} />
    </Suspense>
  );
}
