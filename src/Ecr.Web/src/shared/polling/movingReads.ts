import type { Query, QueryClient } from '@tanstack/react-query';
import { apiFetchResponse, EcrApiError } from '@/api/client';
import { QueuedPollSteps, randomJittered, stepOf } from './pollBackoff';
import { untilTabVisible } from './tabVisibility';

/** Key of the refusal «the project is being moved to another version of its template» (`MigrationMarkerFilter` on the server). */
const StructureChangingMessageKey = 'err.ECR-DOC-4091.structureChanging';

/**
 * ⛔ By the key, not by the code: the same `ECR-DOC-4091` also says «the structure was changed», which asking again does not cure.
 */
function isMoving(error: unknown): error is EcrApiError {
  return error instanceof EcrApiError && error.problem.status === 409
    && error.problem.extensions2?.['messageKey'] === StructureChangingMessageKey;
}

/** The server is ill or unreachable: this is no answer at all, neither about the thing asked nor about a move. */
export function saysNothing(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return true;
  const { status } = error.problem;

  return status >= 500 || status === 408 || status === 429;
}

const awaited = new WeakSet<Error>();

/** Whether this is the refusal of a reading that `followMovingReads` will repeat by itself. A refused saving is never one. */
export function isAwaitedMove(error: unknown): boolean {
  return error instanceof Error && awaited.has(error);
}

/**
 * F380: while a project is being moved to another version of its template, the server refuses every reading of it with `409`. No `4xx` is
 * repeated, so a page opened in those seconds stayed empty until it was reloaded. This refusal passes: it is waited out here, once for all
 * pages, also for the queries with a `retry: false` of their own.
 *
 * ⛔ One page asks ONE question per pause (2, 4, 8, then 15 s, ±20 %), however many of its readings were refused; the rest is read when the
 * move is over. A hidden tab asks nothing, a page that has been left asks nothing either.
 * ⛔ The question goes past the cache: a refetch of a query without data makes it «pending», and the screen would blink at every pause.
 */
export function followMovingReads(client: QueryClient): void {
  let timer: ReturnType<typeof setTimeout> | undefined;
  let asking = false;
  let asked = 0;

  const isWaiting = (query: Query): boolean => query.isActive() && isMoving(query.state.error);
  const waiting = (): Query[] => client.getQueryCache().getAll().filter(isWaiting);

  const goesOn = async (): Promise<boolean> => {
    // A reading by POST has no address to ask again: it is simply repeated.
    const path = waiting().map((query) => (query.state.error as EcrApiError).readPath).find((known) => known !== undefined);
    if (path === undefined) return false;
    try {
      const response = await apiFetchResponse(path);
      void response.body?.cancel();

      return false;
    } catch (error: unknown) {
      return isMoving(error) || saysNothing(error);
    }
  };

  const ask = async (): Promise<void> => {
    timer = undefined;
    asking = true;
    try {
      await untilTabVisible();
      if (waiting().length > 0 && !(await goesOn())) await client.refetchQueries({ predicate: isWaiting });
    } finally {
      asking = false;
    }
    if (waiting().length > 0) schedule();
    else asked = 0;
  };

  const schedule = (): void => {
    if (asking || timer !== undefined) return;
    asked += 1;
    timer = setTimeout(() => void ask(), randomJittered(stepOf(QueuedPollSteps, asked)));
  };

  client.getQueryCache().subscribe((event) => {
    if (event.type !== 'updated' || event.action.type !== 'error' || !isWaiting(event.query)) return;
    awaited.add(event.query.state.error as Error);
    schedule();
  });
}
