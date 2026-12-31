import { useQueries, useQuery } from '@tanstack/react-query';
import { useMemo } from 'react';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { templatesListQuery } from '@/features/templates/templateQueries';
import { methodologyScriptTables } from './api';
import { scriptKeys } from './scriptQueryKeys';
import type {
  TemplateStructureDto,
  TemplateVersionsForTemplate,
} from '@/api/types';
import { expressionMetadata } from '../expressions/api';
import type { ScriptCompletionBase } from './ScriptEditor';
import {
  assembleCompletionBase,
  inputTablesFromDtos,
  liveTemplateVersionId,
  scriptTableCodes,
  templatesToRead,
  type ScriptTemplateSource,
} from './scriptInputTables';
import type { ScriptOutlineDto } from './types';
import { useScriptCatalogue } from './useScriptCatalogue';

const StaleMs = 5 * 60_000;

/**
 * Data for editor completion:
 *  • table columns: one request `GET /api/v1/methodologies/script/tables?codes=`;
 *  • FALLBACK path (only when the endpoint returned nothing or failed): template list → current versions → version structure;
 *  • expression metadata of the `Methodology` dialect (built-in functions).
 * Everything is read only when the script already names tables.
 */
export function useScriptCompletionData(
  outline: ScriptOutlineDto | null,
  methodologyVersionId: number,
  /** The text as it is typed: what it names is described ahead. */
  text = '',
): ScriptCompletionBase {
  const wantsTables = (outline?.tables.length ?? 0) > 0;

  const tableCodes = useMemo(() => scriptTableCodes(outline), [outline]);
  const tableCodesKey = tableCodes.join(',');
  const liveTablesQuery = useQuery({
    queryKey: scriptKeys.tables(tableCodesKey),
    queryFn: () => methodologyScriptTables(tableCodes),
    enabled: tableCodes.length > 0,
    staleTime: StaleMs,
  });
  const liveTables = useMemo(
    () => inputTablesFromDtos(liveTablesQuery.data ?? []),
    [liveTablesQuery.data],
  );
  // The fallback path is enabled only when the endpoint answered empty or with an error.
  const needsFallback =
    wantsTables &&
    (liveTablesQuery.isError || (liveTablesQuery.isSuccess && liveTables.length === 0));

  // ⛔ PSS-19c: all templates (`templatesListQuery`): the table of the 101st template would otherwise have no completion.
  const templates = useQuery({ ...templatesListQuery, enabled: needsFallback, staleTime: StaleMs });

  const toRead = useMemo(
    () => (needsFallback ? templatesToRead(outline, templates.data?.items ?? []) : []),
    [outline, templates.data, needsFallback],
  );
  const ids = useMemo(() => toRead.map((template) => template.id), [toRead]);

  const versions = useQuery({
    queryKey: queryKeys.templates.versionsBatch(ids),
    queryFn: () =>
      apiFetch<TemplateVersionsForTemplate[]>(
        `/api/v1/templates/versions?${ids.map((id) => `ids=${String(id)}`).join('&')}`,
      ),
    enabled: needsFallback && ids.length > 0,
    staleTime: StaleMs,
  });

  const live = useMemo(() => {
    const result: { templateCode: string; versionId: number }[] = [];
    for (const group of versions.data ?? []) {
      const template = toRead.find((candidate) => candidate.id === group.templateId);
      const versionId = liveTemplateVersionId(group.versions);
      if (template !== undefined && versionId !== null) {
        result.push({ templateCode: template.code, versionId });
      }
    }
    return result;
  }, [versions.data, toRead]);

  const structures = useQueries({
    queries: live.map((entry) => ({
      queryKey: queryKeys.templates.version(entry.versionId),
      queryFn: () =>
        apiFetch<TemplateStructureDto>(
          `/api/v1/template-versions/${String(entry.versionId)}/structure`,
        ),
      staleTime: StaleMs,
    })),
  });

  const metadata = useQuery({
    queryKey: scriptKeys.metadata(methodologyVersionId),
    queryFn: () => expressionMetadata('Methodology', { methodologyVersionId }),
    staleTime: StaleMs,
  });

  const sources = useMemo<ScriptTemplateSource[]>(() => {
    const result: ScriptTemplateSource[] = [];
    structures.forEach((query, index) => {
      const entry = live[index];
      if (entry !== undefined && query.data !== undefined) {
        result.push({ templateCode: entry.templateCode, structure: query.data });
      }
    });
    return result;
    // `structures` is a new array on every render; depend on its data.
  }, [live, ...structures.map((query) => query.data)]);

  const functions = metadata.data?.functions;

  // ✎ hse400-direct-ref P1 (AC-5): DOCVALUE source templates come from the same metadata.
  const sourceTemplates = metadata.data?.sources;
  const catalogue = useScriptCatalogue(text);

  return useMemo(
    () =>
      assembleCompletionBase({
        outline,
        sources,
        functions: functions ?? [],
        liveTables,
        sourceTemplates: sourceTemplates ?? [],
        catalogue: catalogue.entries,
        describe: catalogue.describe,
      }),
    [outline, sources, functions, liveTables, sourceTemplates, catalogue],
  );
}
