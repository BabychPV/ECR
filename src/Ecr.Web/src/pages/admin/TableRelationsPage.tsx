import { useMemo, useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Paper, Stack, Table, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useParams } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { TableRelationDto, TemplateStructureDto } from '@/api/types';
import {
  deleteTableRelation,
  saveTableRelation,
  tableRelations,
} from '@/features/tables/api';
import { RelationForm, kindLabel, onSourceChangeLabel } from '@/features/tables/RelationForm';
import {
  draftOf,
  emptyDraft,
  tableOptions,
  type RelationDraft,
} from '@/features/tables/relation';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { PageHeader } from '@/shared/ui/PageHeader';
import { showApiError, showDone } from '@/shared/ui/notify';

/**
 * Editor of relations between version tables (`FV-2.12`, `FV-2.13`).
 *
 * ⛔ The screen exists precisely because `FV-2.13` requires configuring relations **in the
 * web interface, not in configs or code**. Until then `cfg.TableRelationDef` had
 * a table, an entity and no path by which a person could add a relation:
 * the only way was a manual `INSERT` — exactly what the requirement
 * forbids.
 *
 * ⛔ Only the **draft** is edited. A relation is structure: it determines
 * where a table's numbers come from, and a change in a published version would quietly
 * change already submitted forms (`FV-7.1`). The prohibition is held by the domain, not this
 * form; here it is only shown why there is no button.
 *
 * ⚠ The tables to choose from are taken from the version structure (`GET …/structure`), not
 * from a separate route: a second list of the same tables would diverge from
 * the first at the very first structure change.
 */
export function TableRelationsPage(): JSX.Element {
  const params = useParams();
  const versionId = Number(params['versionId']);
  const known = Number.isFinite(versionId);

  const queryClient = useQueryClient();
  const session = useSession();
  const mayEdit = can(session.data, 'Template.Edit');

  const [draft, setDraft] = useState<RelationDraft | null>(null);

  // ⛔ R-06/X-01: a relation was deleted with one click, without a question. A relation
  // determines where a table takes its numbers from — its disappearance quietly changes the form.
  const [removing, setRemoving] = useState<string | null>(null);

  const relations = useQuery({
    queryKey: ['table-relations', versionId],
    queryFn: () => tableRelations(versionId),
    enabled: known,
  });

  const structure = useQuery({
    queryKey: queryKeys.templates.version(versionId),
    queryFn: () =>
      apiFetch<TemplateStructureDto>(`/api/v1/template-versions/${String(versionId)}/structure`),
    enabled: known,
  });

  const tables = useMemo(() => tableOptions(structure.data), [structure.data]);

  // ⛔ Whether the version is frozen is stated by the SERVER — and it says so in the ENVELOPE, not in
  // each relation. A version without any relation is the most common case
  // (the mechanism is optional), and a per-element answer would be silent on it: the button
  // "new relation" would stand on a published version, where the server would refuse
  // anyway (`ECR-TMPL-0409`). A shown but non-working button is worse than an
  // absent one.
  const frozen = relations.data !== undefined && !relations.data.isEditable;
  const editable = mayEdit && !frozen;

  const save = useMutation({
    mutationFn: (next: RelationDraft) => saveTableRelation(versionId, next),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['table-relations', versionId] });
      setDraft(null);
      showDone(t('tables.relationSaved'));
    },
    onError: showApiError,
  });

  const remove = useMutation({
    mutationFn: (code: string) => deleteTableRelation(versionId, code),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['table-relations', versionId] });
      setRemoving(null);
      showDone(t('tables.relationDeleted'));
    },
    onError: showApiError,
  });

  return (
    <Stack gap="md">
      <PageHeader
        title={t('tables.relationsTitle')}
        actions={
          editable && (
            <Button variant="default" onClick={() => setDraft(emptyDraft())}>
              {t('tables.newRelation')}
            </Button>
          )
        }
      />

      {/* ⚠ The explanation is on the screen, not in the help: an empty list here
          means "tables are independent", not "not configured yet", and without this
          line the first reader would look for what is missing. */}
      <Alert color="statusWarning">{t('tables.optionalHint')}</Alert>

      {frozen && <Alert color="statusWarning" title={t('tables.readOnly')}>{t('tables.readOnlyHint')}</Alert>}

      <AsyncBoundary<TableRelationDto[]>
        isPending={relations.isPending && known}
        error={relations.error}
        data={known ? relations.data?.relations : []}
        isEmpty={(list) => list.length === 0}
        emptyTitle={t('tables.noRelations')}
        emptyHint={t('tables.noRelationsHint')}
        skeleton="table"
        onRetry={() => void relations.refetch()}
      >
        {(list) => (
          <Table striped withTableBorder className="ecr-sticky-head">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('tables.relationCode')}</Table.Th>
                <Table.Th>{t('tables.relationKind')}</Table.Th>
                <Table.Th>{t('tables.sourceTable')}</Table.Th>
                <Table.Th>{t('tables.targetTable')}</Table.Th>
                <Table.Th>{t('tables.onSourceChange')}</Table.Th>
                <Table.Th />
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {list.map((relation) => (
                <Table.Tr key={relation.id}>
                  <Table.Td>
                    <Group gap="xs">
                      <Text>{relation.code}</Text>
                      {!relation.isActive && (
                        <Badge variant="light" color="gray">
                          {t('tables.inactive')}
                        </Badge>
                      )}
                    </Group>
                  </Table.Td>
                  <Table.Td>{kindLabel(relation.relationKind)}</Table.Td>
                  <Table.Td>{relation.sourceTableCode}</Table.Td>
                  <Table.Td>{relation.targetTableCode}</Table.Td>
                  <Table.Td>{onSourceChangeLabel(relation.onSourceChange)}</Table.Td>
                  <Table.Td>
                    {editable && (
                      <Group gap="xs">
                        <Button
                          size="xs"
                          variant="subtle"
                          onClick={() => setDraft(draftOf(relation))}
                        >
                          {t('tables.editRelation')}
                        </Button>
                        <Button
                          size="xs"
                          variant="subtle"
                          color="statusError"
                          // ⚠ Only on the pressed button, not on all rows.
                          loading={remove.isPending && remove.variables === relation.code}
                          onClick={() => setRemoving(relation.code)}
                        >
                          {t('tables.deleteRelation')}
                        </Button>
                      </Group>
                    )}
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        )}
      </AsyncBoundary>

      <ConfirmModal
        opened={removing !== null}
        title={t('tables.deleteRelationTitle', { code: removing ?? '' })}
        text={t('tables.deleteRelationText')}
        verb={t('tables.deleteRelation')}
        isPending={remove.isPending}
        onConfirm={() => {
          if (removing !== null) remove.mutate(removing);
        }}
        onClose={() => setRemoving(null)}
      />

      {draft !== null && (
        <Paper withBorder p="md">
          <Stack gap="sm">
            <Text fw={600}>{t('tables.relationForm')}</Text>

            {/*
              ⛔ Directive D15 §0, rule L10: the table list was built as
              `tableOptions(structure.data)`, so a `GET …/structure` failure
              gave EMPTY "source table" and "target table" lists.
              This reads unambiguously and wrongly — "this version has no tables",
              — and the administrator goes to check the version structure instead of
              retrying the request. The boundary (`AsyncBoundary` above) concerns RELATIONS,
              not the structure, and showed this failure nowhere.

              ⚠ The form is not drawn at all: both lists in it are mandatory, and
              a form without them lets you add nothing — it only promises.

              ⚠ While the structure is in flight, the form is in place but unavailable:
              an empty list would mean a fact nobody has read yet.
            */}
            {structure.error !== null ? (
              <ErrorAlert error={structure.error} onRetry={() => void structure.refetch()} />
            ) : (
              <RelationForm
                draft={draft}
                tables={tables}
                disabled={!editable || structure.isPending}
                saving={save.isPending}
                onChange={setDraft}
                onSubmit={() => save.mutate(draft)}
              />
            )}
          </Stack>
        </Paper>
      )}
    </Stack>
  );
}
