import { Suspense, lazy, type JSX } from 'react';
import type { ReadersQuestion } from './useSaveWithReaders';

/** F158: the question is rare, so it is not in the chunk of the route (`D-132`). */
const ValueReadersAlert = lazy(async () => ({ default: (await import('./ValueReadersAlert')).ValueReadersAlert }));

/** The place of the question of `useSaveWithReaders`: nothing while nothing is asked. */
export function ReadersQuestionAlert({ question }: { readonly question: ReadersQuestion | null }): JSX.Element | null {
  return question === null ? null : (
    <Suspense fallback={null}>
      <ValueReadersAlert question={question} />
    </Suspense>
  );
}
