import type { JSX } from 'react';
import { List, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { sourceEntityLabel } from '@/features/mapping/piafCatalogApi';
import { t } from '@/shared/i18n';

/*
 * ✎ all1217-pi-data-flow (PI-FLOW v2, Q3 людини «де видно, звідки методика бере дані»): для кожного поля скрипту — яка
 * сутність джерела (PI тощо) його заповнює; і потоки розрахунку методології з їхньою сутністю. Лише читання.
 */

export type MethodologyInputSources = components['schemas']['MethodologyInputSourcesDto'];
type Collector = components['schemas']['ColumnChainCollectorDto'];

/** Ключ кешу — окремий від `derivedInputs`: інший запит, інша свіжість (мапінги змінюються на екрані джерел). */
export const inputSourcesKey = (versionId: number) => ['methodologies', 'inputSources', versionId] as const;

/** ⛔ Адреса — одним літералом (сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі`). */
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
    // Відповідь без переліків (старий сервер, чужа підміна) — як «нічого не відомо», без падіння таблиці входів.
    select: wellFormed,
  });
}

function wellFormed(data: MethodologyInputSources): MethodologyInputSources | undefined {
  const raw = data as Partial<MethodologyInputSources> | null;
  return raw !== null && Array.isArray(raw.fields) && Array.isArray(raw.streams) ? data : undefined;
}

/** Підпис збирача: «Flert_real · Атрибут шаблону · FlareValve_EDV › CalculatedFlow ← CalculatedFlow». */
export function collectorText(collector: Collector): string {
  const entity = sourceEntityLabel(collector.entityKind, collector.ownerCode, collector.entityCode);
  const field = collector.sourceField.length > 0 && collector.sourceField !== collector.entityCode ? ` ← ${collector.sourceField}` : '';

  return `${collector.sourceCode} · ${entity}${field}`;
}

/** Комірка «Звідки дані» для поля скрипту. */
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

/** Потоки розрахунку методології: «потік ← джерело · сутність» (без сутності — власний запит потоку). */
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
