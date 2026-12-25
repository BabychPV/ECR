import type { JSX } from 'react';
import { Code, Table } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { Timestamp } from '@/shared/ui/Timestamp';
import { MethodologySection } from './MethodologySection';

/** One version publication from the `aud.PublicationEvent` journal. */
export type MethodologyPublicationEntry = components['schemas']['MethodologyPublicationEntry'];

/** The newest publications, and of how many when there are more. */
export type MethodologyPublications = components['schemas']['MethodologyPublicationsDto'];

/** The methodology publication journal — `GET /api/v1/methodologies/{id}/publications`. */
export function methodologyPublications(methodologyId: number): Promise<MethodologyPublications> {
  return apiFetch<MethodologyPublications>(`/api/v1/methodologies/${String(methodologyId)}/publications`);
}

/** How many changed values of the golden set are recorded in the publication diff. */
function changedValues(diffJson: string | null | undefined): number | null {
  if (diffJson === null || diffJson === undefined || diffJson.length === 0) {
    return null;
  }

  try {
    const parsed = JSON.parse(diffJson) as { Changes?: unknown[]; changes?: unknown[] };
    const changes = parsed.Changes ?? parsed.changes;

    return Array.isArray(changes) ? changes.length : null;
  } catch {
    return null;
  }
}

/**
 * The journal of methodology version publications (F-16, fourth UX round).
 *
 * ⛔ Publication is the most dangerous operation of the system (FR-9.6), and each one writes
 * the reason and a diff of the RESULTS to `aud.PublicationEvent`. Until now this journal had
 * neither a route nor a screen: "who changed the methodology, when and why" could be
 * found out only by querying the database, and the author — only as a number.
 *
 * ⚠ The query key is under the prefix of the version list: publication invalidates exactly
 * that, and the journal refreshes together with the list, without a separate call.
 */
export function MethodologyPublicationsPanel({ methodologyId }: { readonly methodologyId: number }): JSX.Element {
  const publications = useQuery({
    queryKey: [...queryKeys.methodologies.versionsOf(methodologyId), 'publications'],
    queryFn: () => methodologyPublications(methodologyId),
  });

  return (
    // ⚠ The journal is the only section collapsed by default (`KIT.md` §4, "the rare goes into collapsed
    // sections"): it is history, not a step in bringing a version to readiness, like the other panels.
    <MethodologySection sectionId="publications" title={t('methodologies.publications')} defaultExpanded={false}>

      <AsyncBoundary<MethodologyPublications>
        isPending={publications.isPending}
        error={publications.error}
        data={publications.data}
        isEmpty={(list) => list.items.length === 0}
        emptyTitle={t('methodologies.publicationsEmpty')}
        skeleton="table"
        onRetry={() => void publications.refetch()}
      >
        {(list) => (
          <>
          <Table striped withTableBorder>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('methodologies.publishedAt')}</Table.Th>
                <Table.Th>{t('methodologies.version')}</Table.Th>
                <Table.Th>{t('methodologies.publishedBy')}</Table.Th>
                <Table.Th>{t('methodologies.publicationReason')}</Table.Th>
                <Table.Th>{t('methodologies.publicationChanges')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {list.items.map((entry) => (
                <Table.Tr key={String(entry.id)}>
                  <Table.Td>
                    <Timestamp value={entry.changedAt} />
                  </Table.Td>
                  <Table.Td>{entry.version}</Table.Td>
                  {/* ⚠ The name, not a number; if the account no longer exists — only then the identifier. */}
                  <Table.Td>{entry.changedByName ?? <Code>{entry.changedByUserId}</Code>}</Table.Td>
                  <Table.Td>{entry.changeReason ?? '—'}</Table.Td>
                  <Table.Td>{changedValues(entry.resultDiffJson) ?? '—'}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
          <ListPartNote part={list.part} />
          </>
        )}
      </AsyncBoundary>
    </MethodologySection>
  );
}
