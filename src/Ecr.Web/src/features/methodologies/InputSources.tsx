import type { JSX } from 'react';
import { List, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { sourceEntityLabel } from '@/features/mapping/piafCatalogApi';
import { t } from '@/shared/i18n';

/*
 * ✎ all1217-pi-data-flow (PI-FLOW v2, human's Q3 "where to see where the methodology takes its data"): for each script field - which
 * source entity (PI etc.) fills it; and the methodology calculation flows with their entity. Read only.
 */

export type MethodologyInputSources = components['schemas']['MethodologyInputSourcesDto'];
type Collector = components['schemas']['ColumnChainCollectorDto'];

/** Cache key - separate from `derivedInputs`: a different request, different freshness (mappings change on the sources screen). */
export const inputSourcesKey = (versionId: number) => ['methodologies', 'inputSources', versionId] as const;

/** ⛔ The URL is a single literal (guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі`). */
export function fetchMethodologyInputSources(methodologyId: number, versionId: number): Promise<MethodologyInputSources> {
  return apiFetch<MethodologyInputSources>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/input-sources`,
  );
}

export function useMethodologyInputSources(methodologyId: number, versionId: number) {
  return useQuery({
    queryKey: inputSourcesKey(versionId),
    queryFn: () => fetchMethodologyInputSources(methodologyId, versionId),
    staleTime: 60_000,
        // A response without lists (an old server, someone else's substitution) - as "nothing is known", without breaking the inputs table.
    select: wellFormed,
  });
}

function wellFormed(data: MethodologyInputSources): MethodologyInputSources | undefined {
  const raw = data as Partial<MethodologyInputSources> | null;
  return raw !== null && Array.isArray(raw.fields) && Array.isArray(raw.streams) ? data : undefined;
}

/** Collector label: "Flert_real · Template attribute · FlareValve_EDV › CalculatedFlow ← CalculatedFlow". */
export function collectorText(collector: Collector): string {
  const entity = sourceEntityLabel(collector.entityKind, collector.ownerCode, collector.entityCode);
  const field = collector.sourceField.length > 0 && collector.sourceField !== collector.entityCode ? ` ← ${collector.sourceField}` : '';

  return `${collector.sourceCode} · ${entity}${field}`;
}

/** The "Where the data comes from" cell for a script field. */
export function InputSourceCell({
  fieldCode,
  sources,
}: {
  readonly fieldCode: string;
  readonly sources: MethodologyInputSources | undefined;
}): JSX.Element {
  if (sources === undefined) {
    return (
      <Text size="xs" c="dimmed">
        …
      </Text>
    );
  }

  const field = sources.fields.find((candidate) => candidate.fieldCode.toLowerCase() === fieldCode.toLowerCase());
  if (field === undefined || field.collectedBy.length === 0) {
    return (
      <Text size="xs" c="dimmed" data-input-source={fieldCode} data-input-source-kind="document">
        {t('piflow2.fromDocument')}
      </Text>
    );
  }

  return (
    <Stack gap="xs" data-input-source={fieldCode} data-input-source-kind="collected">
      {field.collectedBy.map((collector) => (
        <Text key={`${String(collector.entityId)}:${collector.sourceField}`} size="xs">
          {t('piflow2.fromSource', { source: collectorText(collector) })}
        </Text>
      ))}
    </Stack>
  );
}

/** Methodology calculation flows: "flow ← source · entity" (without an entity - the flow's own request). */
export function InputStreams({ sources }: { readonly sources: MethodologyInputSources | undefined }): JSX.Element | null {
  if (sources === undefined || sources.streams.length === 0) return null;
  const streams = sources.streams;

  return (
    <Stack gap="xs" data-testid="methodology-input-streams">
      <Text size="sm" fw={600}>
        {t('piflow2.streamsTitle')}
      </Text>
      <List size="sm" spacing="xs">
        {streams.map((stream) => (
          <List.Item key={stream.calcSubjectId} data-input-stream={stream.code}>
            {stream.source === null || stream.source === undefined
              ? t('piflow2.streamOwnQuery', { stream: stream.code, source: stream.sourceCode })
              : t('piflow2.streamFrom', { stream: stream.code, source: collectorText(stream.source) })}
          </List.Item>
        ))}
      </List>
    </Stack>
  );
}
