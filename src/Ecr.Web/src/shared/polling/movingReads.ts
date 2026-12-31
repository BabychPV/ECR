import type { Query, QueryClient } from '@tanstack/react-query';
import { apiFetchResponse, EcrApiError } from '@/api/client';
import { QueuedPollSteps, randomJittered, stepOf } from './pollBackoff';
import { untilTabVisible } from './tabVisibility';

/** Key of the refusal «the project is being moved to another version of its template» (`MigrationMarkerFilter` on the server). */
const StructureChangingMessageKey = 'err.ECR-DOC-4091.structureChanging';

/** A move that lasts longer may have broken off: the person gets the code, the correlation id and «Retry» for support. */
export const LongMoveMs = 5 * 60_000;

/** No answer by then is no answer: the next question may go. */
export const AnswerLimitMs = 15_000;

/**
 * ⛔ By the key, not by the code: the same `ECR-DOC-4091` also says «the structure was changed», which asking again does not cure.
 */
function isMoving(error: unknown): error is EcrApiError {
  return error instanceof EcrApiError && error.problem.status === 409
    && error.problem.extensions2?.['messageKey'] === StructureChangingMessageKey;
}

/** F381: the document is on another version than the page shows; nothing was saved. Asking again does not cure it, reading the page anew does. */
export function isStructureChanged(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.extensions2?.['messageKey'] === 'err.ECR-DOC-4091.structureChanged';
}

/** The server is ill or unreachable: this is no answer at all, neither about the thing asked nor about a move. */
export function saysNothing(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return true;
  const { status } = error.problem;

  return status >= 500 || status === 408 || status === 429;
}

/** `work`, but not waited for longer than `ms`: then `late`. */
export async function within<T>(ms: number, work: Promise<T>, late: T): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    return await Promise.race([work, new Promise<T>((resolve) => { timer = setTimeout(() => resolve(late), ms); })]);
  } finally {
    clearTimeout(timer);
  }
}

/** A refused reading that is waited out - since when its project refuses (ms). */
const awaited = new WeakMap<Error, number>();

/** Since when the move is waited for; `null` - not the refusal of a reading that `followMovingReads` repeats. A refused saving is never one. */
export function awaitedSince(error: unknown): number | null {
  return error instanceof Error ? (awaited.get(error) ?? null) : null;
}

export function isAwaitedMove(error: unknown): boolean {
  return awaitedSince(error) !== null;
}

/** Whether the refusal is about this document: every address under `/documents/{id}` names it; without a name it may be. */
export function concernsDocument(error: unknown, documentId: number): boolean {
  const named = isMoving(error) ? error.problem.extensions2?.['documentId'] : null;

  return named === undefined || Number(named) === documentId;
}

let waitingNow: () => readonly Query[] = () => [];

/**
 * ⛔ While the page waits for a move it shows the former structure, and the server takes savings again some seconds before the page has read the
 * new one: a number typed under the former title would go to the same code with another meaning. So nothing is sent: throws the refusal the
 * server gave to the page, and the edit is held like any refused one.
 */
export function refuseWhileMoving(documentId: number): void {
  const refused = waitingNow().map((query) => query.state.error).find((error) => concernsDocument(error, documentId));
  if (refused instanceof EcrApiError) throw new EcrApiError(refused.problem);
}

/** F381: an edit typed under the titles of another version than the table shows now. (Here, not in the grid: its chunk is at the limit.) */
export function isTypedBeforeMove(
  slice: { readonly templateVersionId?: number | null } | undefined,
  edit: { readonly shownVersion?: number | null | undefined },
): boolean {
  const shown = slice?.templateVersionId;

  return shown != null && edit.shownVersion != null && edit.shownVersion !== shown;
}

let readChanged: () => void = () => {};

/** A refused change that shows the page is of a former version: the page reads itself anew, as at the end of a move it waited for. */
export function readAnewIfChanged(error: unknown): void {
  if (isStructureChanged(error)) readChanged();
}

/** What was refused and what of it still is; the rest of the page is to be read anew. */
export interface MoveOver {
  /** Refused by a project whose move is over. */
  readonly released: (query: Query) => boolean;
  /** Refused by a project that is still being moved. */
  readonly held: (query: Query) => boolean;
}

/**
 * F380: while a project is being moved to another version of its template, the server refuses every reading of it with `409`. No `4xx` is
 * repeated, so a page opened in those seconds stayed empty until it was reloaded. This refusal passes: it is waited out here, once for all
 * pages, also for the queries with a `retry: false` of their own.
 *
 * ⛔ One page asks ONE question per project and pause (2, 4, 8, then 15 s, ±20 %), however many of its readings were refused. A hidden tab
 * asks nothing, a page that has been left asks nothing either.
 * ⛔ The question goes past the cache: a refetch of a query without data makes it «pending», and the screen would blink at every pause.
 *
 * @param readAnew Reads the page when a move is over - all of it, also what was not refused: it is of the former version.
 */
export function followMovingReads(client: QueryClient, readAnew: (over: MoveOver) => Promise<void>): void {
  let timer: ReturnType<typeof setTimeout> | undefined;
  let asking = false;
  let asked = 0;
  const since = new Map<string, number>();

  const isWaiting = (query: Query): boolean => query.isActive() && isMoving(query.state.error);
  const waiting = (): Query[] => client.getQueryCache().getAll().filter(isWaiting);
  const projectOf = (query: Query): string => {
    const project = isMoving(query.state.error) ? query.state.error.problem.extensions2?.['projectId'] : undefined;
    return typeof project === 'string' || typeof project === 'number' ? String(project) : '';
  };
  waitingNow = waiting;

  // Several refusals of one page (tables, header) - one reading.
  let readingChanged = false;
  readChanged = (): void => {
    if (readingChanged) return;
    readingChanged = true;
    void readAnew({ released: () => false, held: isWaiting }).finally(() => { readingChanged = false; });
  };

  const goesOn = async (project: string): Promise<boolean> => {
    // A reading by POST has no address to ask again: it is simply repeated.
    const path = waiting().filter((query) => projectOf(query) === project)
      .map((query) => (query.state.error as EcrApiError).readPath).find((known) => known !== undefined);
    if (path === undefined) return false;
    const giveUp = new AbortController();
    try {
      const response = await within<Response | null>(AnswerLimitMs, apiFetchResponse(path, { signal: giveUp.signal }), null);
      if (response === null) {
        giveUp.abort();
        return true;
      }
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
      const projects = [...new Set(waiting().map(projectOf))];
      const moving = new Set((await Promise.all(projects.map(async (project) => ((await goesOn(project)) ? [project] : [])))).flat());
      const over = projects.filter((project) => !moving.has(project));
      if (over.length > 0) {
        await readAnew({
          released: (query) => isWaiting(query) && !moving.has(projectOf(query)),
          held: (query) => isWaiting(query) && moving.has(projectOf(query)),
        });
      }
    } finally {
      asking = false;
    }
    const left = waiting();
    for (const project of since.keys()) if (!left.some((query) => projectOf(query) === project)) since.delete(project);
    if (left.length > 0) schedule();
    else asked = 0;
  };

  const schedule = (): void => {
    if (asking || timer !== undefined) return;
    asked += 1;
    timer = setTimeout(() => void ask(), randomJittered(stepOf(QueuedPollSteps, asked)));
  };

  client.getQueryCache().subscribe((event) => {
    if (event.type !== 'updated' || event.action.type !== 'error' || !isWaiting(event.query)) return;
    const project = projectOf(event.query);
    const first = since.get(project) ?? Date.now();
    since.set(project, first);
    awaited.set(event.query.state.error as Error, first);
    schedule();
  });
}
