/** Listeners that come with their own chunk, after the grid is on the screen. Gives the removal: called before the chunk came, nothing is installed. */
export function attachLater<T>(load: Promise<T>, install: (piece: T) => () => void): () => void {
  let remove: (() => void) | undefined;
  let gone = false;
  // The chunk did not come: the grid works without this addition.
  load.then((piece) => { if (!gone) remove = install(piece); }, () => undefined);

  return () => {
    gone = true;
    remove?.();
  };
}
