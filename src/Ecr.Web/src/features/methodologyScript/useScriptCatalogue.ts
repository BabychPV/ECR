import type { ScriptCatalogueEntry } from './scriptCatalogue';

const Nothing: readonly ScriptCatalogueEntry[] = [];

/**
 * F400: the only place that will know the endpoint of the catalogue and turn its answer into the entries of the editor.
 *
 * ⚠ The contract of the endpoint is not settled (what a script may insert, the names of PI fields), so for now the editor knows of
 * nothing here and shows what it did before: tables, columns, functions, constants.
 */
export function useScriptCatalogue(): readonly ScriptCatalogueEntry[] {
  return Nothing;
}
