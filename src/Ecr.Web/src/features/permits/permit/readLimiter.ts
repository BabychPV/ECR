/**
 * Concurrency limiter: no more than `max` tasks at once, the rest wait in a queue (FIFO). A freed slot is handed
 * to the next in the queue without a gap, so the limit is not exceeded even between one task finishing and another starting.
 */
export function createLimiter(max: number): <T>(task: () => Promise<T>) => Promise<T> {
  let active = 0;
  const waiting: (() => void)[] = [];

  return async function run<T>(task: () => Promise<T>): Promise<T> {
    if (active < max) active += 1;
    else await new Promise<void>((resolve) => waiting.push(resolve));

    try {
      return await task();
    } finally {
      const next = waiting.shift();
      if (next === undefined) active -= 1;
      else next();
    }
  };
}

/**
 * How many registry row read requests at once (form pickers and paste): the same number of «workers» as in the
 * binding scan (`useBindingsScan`, 4), - the page does not keep dozens of requests in flight.
 */
export const PickerConcurrency = 4;
