import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * Guard: every server action that changes the data of a document refreshes the calculation status through the shared function
 * (`refreshAfterDataChange`; cells - its core `refreshStaleness`).
 *
 * ⛔ The list of actions is the CONTRACT, not this file: a new write action under `/documents/{id}/…` that is in neither list is
 * red until somebody decides whether it changes data - and if it does, names the module that refreshes the status.
 */
const spec = JSON.parse(readFileSync(resolve(process.cwd(), '../../contracts/openapi.snapshot.json'), 'utf8').replace(/^\uFEFF/, '')) as {
  paths: Record<string, Record<string, unknown>>;
};

/** Action → the modules that react to its success. */
const ChangesData: Readonly<Record<string, readonly string[]>> = {
  // Typing, paste, fill, clear, undo/redo, formula override and restore, «restore my edits» - all are this one request.
  'PATCH /cells': ['features/grid/useCellPatch.ts', 'features/grid/documentPending.ts'],
  'POST /rows': ['features/grid/useAddRow.ts'],
  'DELETE /tables/{}/rows/{}': ['features/grid/useDeleteRow.ts'],
  'POST /import/apply': ['features/import/ImportPanel.tsx', 'features/import/followImportJob.ts'],
  'PATCH /header': ['features/documents/DocumentHeaderPanel.tsx'],
  'POST /permit-bindings/{}/refresh': ['features/permits/bindings/PermitRefreshStrip.tsx'],
  'POST /permit-history/rows': ['features/permits/history/usePermitChanges.ts'],
  'POST /permit-history/rows/undo': ['features/permits/history/usePermitChanges.ts'],
  'POST /permit-history/header': ['features/permits/history/usePermitChanges.ts'],
  'POST /permit-history/header/undo': ['features/permits/history/usePermitChanges.ts'],
  'PUT /permit-history/splits': ['features/permits/history/usePermitChanges.ts'],
  'POST /sheets/{}/copies': ['features/documents/sheetCopies/SheetCopyBar.tsx'],
  'DELETE /sheet-copies/{}': ['features/documents/sheetCopies/SheetCopyBar.tsx'],
  // The data changes when the job of the server has ended, not with the answer.
  'POST /source-refresh': ['features/documents/sourceRefresh/SourceRefresh.tsx'],
};

/** Actions that do not change the input data of an open document (or remove the document itself). */
const NotData: ReadonlySet<string> = new Set([
  // The document as a whole. A migration runs as a job; its end resets the whole query cache (`useMigrationJobCompletion`).
  'DELETE ', 'POST /purge', 'POST /business-key', 'POST /owner', 'POST /migrate-version',
  // Workflow, checks and calculation itself.
  'POST /submit', 'POST /approve', 'POST /recall', 'POST /reopen', 'POST /period-reopen', 'DELETE /period-reopen',
  'POST /validate', 'POST /revalidate', 'POST /recalculate', 'POST /source-impact/recalculate-approved',
  // A decision about values of a source that wait: changes no number.
  'POST /waiting-values/decision',
  // Handovers of the right to edit («Filled» included).
  'POST /edit-assignments', 'POST /edit-assignments/apply-set', 'POST /edit-assignments/copy', 'DELETE /edit-assignments/{}',
  'POST /edit-assignments/{}/fill', 'POST /edit-assignments/{}/reassign-issuer', 'POST /edit-assignments/{}/recall',
  'POST /edit-assignments/{}/return', 'POST /edit-assignments/{}/validate',
  // Appearance, names, locks, chat, files.
  'PATCH /tables/{}/cell-styles', 'PUT /sheets/{}/name', 'POST /row-locks', 'DELETE /row-locks/{}',
  'POST /tables/{}/messages', 'PATCH /tables/{}/messages/{}', 'DELETE /tables/{}/messages/{}', 'PUT /tables/{}/read',
  'POST /export', 'POST /calculation-results/year/export', 'POST /import/preview',
  // Reads sent as POST (paging): rows by key, a filter/sort of a long table, a search in the values of a column.
  'POST /tables/{}/rows/by-keys',
  'POST /tables/{}/query', 'POST /tables/{}/columns/{}/distinct',
]);

const Prefix = /^\/api\/v1\/documents\/\{[^}]+\}/;

function writeActions(): string[] {
  return Object.entries(spec.paths)
    .filter(([path]) => Prefix.test(path))
    .flatMap(([path, operations]) =>
      Object.keys(operations)
        .filter((method) => ['post', 'put', 'patch', 'delete'].includes(method))
        .map((method) => `${method.toUpperCase()} ${path.replace(Prefix, '').replace(/\{[^}]+\}/g, '{}')}`),
    );
}

/** Code without comments: a mention in an explanation is not a call. */
function codeOf(file: string): string {
  return readFileSync(resolve(process.cwd(), 'src', file), 'utf8')
    .replace(/\/\*[\s\S]*?\*\//g, '')
    .replace(/^\s*\/\/.*$/gm, '');
}

describe('every change of the document data refreshes the calculation status', () => {
  it('each write action of a document is classified', () => {
    const actions = writeActions();
    expect(actions.length).toBeGreaterThan(40);
    expect(actions.filter((action) => !(action in ChangesData) && !NotData.has(action))).toEqual([]);
  });

  it.each([...new Set(Object.values(ChangesData).flat())])('%s calls the shared refresh', (file) => {
    const calls = /\b(refreshAfterDataChange|refreshStaleness)\(/.test(codeOf(file));
    expect(calls, `${file} changes document data but does not refresh the calculation status`).toBe(true);
  });
});
