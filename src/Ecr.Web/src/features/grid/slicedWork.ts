/** How many rows are worked through between two pauses: about a millisecond of work. */
export const StepRows = 500;

/** Work that can pause between rows: run to its end at once (`finish`) or in slices of the main thread (`runSliced`). */
export type Steps<T> = Generator<undefined, T, undefined>;

export function finish<T>(steps: Steps<T>): T {
  for (;;) {
    const step = steps.next();
    if (step.done === true) return step.value;
  }
}

/** Main-thread time of one slice, ms: input and drawing get their turn after it. */
const SliceMs = 12;

/** One slice of the work; `null`: it has not finished yet. */
export function runSlice<T>(steps: Steps<T>): { readonly value: T } | null {
  const until = performance.now() + SliceMs;
  do {
    const step = steps.next();
    if (step.done === true) return { value: step.value };
  } while (performance.now() < until);

  return null;
}

/**
 * Runs the steps in slices with the page alive between them; `done` gets the result. Returns the cancel function: after it `done`
 * is never called. ⛔ Not a worker: copying the slice to one costs more than the work itself (6,430 × 60: about 10 ms).
 */
export function runSliced<T>(steps: Steps<T>, done: (value: T) => void): () => void {
  let timer: ReturnType<typeof setTimeout> | null = null;
  const slice = (): void => {
    timer = null;
    const result = runSlice(steps);
    if (result === null) timer = setTimeout(slice, 0);
    else done(result.value);
  };
  timer = setTimeout(slice, 0);

  return () => {
    if (timer !== null) clearTimeout(timer);
    timer = null;
  };
}
