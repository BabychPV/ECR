import type { QueryClient } from '@tanstack/react-query';
import { refreshTableStatus } from '@/features/documents/tableStatusKey';
import { claimPartFailure } from '@/shared/ui/partFailures';

type Module = typeof import('./refreshIssues');
let loaded: Module | null = null;
const load = async (): Promise<Module> => (loaded ??= await import('./refreshIssues'));

/** Loads `refreshIssues.ts` in advance: the table is on the screen, a save may follow. */
export const preloadRefreshIssues = (): void => void load().catch(claimPartFailure);

/**
 * Grid chunk budget (PSS-20): what a save and the end of its recalculation re-read is not needed to draw a table. Loaded - runs at once, in the
 * same event; not yet - as soon as it comes. It could not be loaded: everything of the document is read again, nothing stays old in silence.
 */
export function whenRefreshIssues(client: QueryClient, documentId: number, run: (module: Module) => void): void {
  if (loaded !== null) {
    run(loaded);
    return;
  }
  void load().then(run, (error: unknown) => {
    claimPartFailure(error);
    void client.invalidateQueries({ queryKey: ['document', documentId] });
    refreshTableStatus(client, documentId);
  });
}
