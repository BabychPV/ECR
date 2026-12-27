import { useMemo, useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Modal, Select, Table, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { TemplateDiffDto, TemplateVersionPage } from '@/api/types';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { t } from '@/shared/i18n';
import { changeClassLabel, diffKindLabel, diffValueLabel } from './enumLabels';
import { versionLabel } from './versionLabel';
import './versionDiff.css';

type VersionSummary = TemplateVersionPage['items'][number];

/**
 * Comparison of two template versions (`FR-7.3`, `FR-7.4`).
 *
 * ⛔ `GET /template-versions/{id}/diff/{otherId}` had no consumer in the client
 * at all. The thirteenth guard did not see this by construction: it checks
 * only WRITE actions. And the answer to the question "what exactly will change if documents
 * are moved to the new version" existed and was unreachable — i.e. the migration
 * decision was made blindly.
 *
 * ⛔ The main thing here is the **change class**, not the list. `Breaking` in a version with
 * documents is rejected (`ECR-SCHM-0409`), `Guarded` requires a migration
 * strategy; to see this BEFORE the attempt, not from a refusal — is the point of the screen.
 *
 * ⚠ The number of affected documents is shown alongside: the same change on a version
 * without documents is safe, and on a version with a thousand it is an event.
 */
export function VersionDiff({
  templateVersionId,
  versions,
}: {
  templateVersionId: number;

  /**
   * Versions of THE SAME template — from the list the page already reads.
   *
   * ⛔ R-09/R-10: the second version was entered as a number in `NumberInput`: any id
   * (including a version of ANOTHER template) went into the request, and the request flew on every
   * key ("1" → "12" → "123"). A choice from the list of the own template's versions removes
   * both: there is no foreign version in it, and the request is one — on choosing.
   */
  versions: readonly VersionSummary[] | undefined;
}): JSX.Element {
  const [opened, setOpened] = useState(false);

  return (
    <>
      <Button variant="default" onClick={() => setOpened(true)}>
        {t('version.diff')}
      </Button>

      <VersionDiffDialog
        templateVersionId={templateVersionId}
        versions={versions}
        opened={opened}
        onClose={() => setOpened(false)}
      />
    </>
  );
}

/**
 * The comparison dialog itself — without a button.
 *
 * ⚠ A separate export for the route budget (`D-132`): the version constructor header holds only the button
 * (`VersionDiffButton.tsx`), and this dialog together with `Select` loads behind `import()` when it is opened.
 * The chosen second version lives here and survives closing — as before, when the dialog stood next to the button.
 */
export function VersionDiffDialog({
  templateVersionId,
  versions,
  opened,
  onClose,
}: {
  templateVersionId: number;
  versions: readonly VersionSummary[] | undefined;
  opened: boolean;
  onClose: () => void;
}): JSX.Element {
  const [otherId, setOtherId] = useState<number | null>(null);

  const options = useMemo(
    () =>
      (versions ?? [])
        .filter((version) => version.id !== templateVersionId)
        .map((version) => ({ value: String(version.id), label: versionLabel(version) === version.version ? `v${version.version}` : versionLabel(version) })),
    [versions, templateVersionId],
  );

  const numberOf = (versionId: number): string =>
    versions?.filter((version) => version.id === versionId).map(versionLabel)[0] ?? String(versionId);

  const diff = useQuery({
    queryKey: queryKeys.templates.versionDiff(templateVersionId, otherId),
    queryFn: () =>
      apiFetch<TemplateDiffDto>(`/api/v1/template-versions/${templateVersionId}/diff/${otherId ?? 0}`),
    enabled: opened && otherId !== null,
  });

  // ⛔ Focus after closing is returned by `useRestoreFocus`, not Mantine's `returnFocus`: that one remembers the button
  // only on the `opened` false → true change, and from `VersionDiffButton` the dialog mounts already open (a lazy chunk
  // after a click) — focus would fall to `BODY`.
  useRestoreFocus(opened);

  return (
    <Modal opened={opened} onClose={onClose} title={t('version.diff')} size="min(95vw, 1800px)" returnFocus={false}>
      <Select
        label={t('version.diffOther')}
        description={t('version.diffOtherHint')}
        data={options}
        value={otherId === null ? null : String(otherId)}
        onChange={(value) => setOtherId(value === null ? null : Number(value))}
        nothingFoundMessage={t('version.diffNoOther')}
        searchable
        data-autofocus
      />

      {/*
       * ⚠ While the second version is not set, `data` is `undefined`: the request has not
       * been made yet, and the wrapper says exactly this, not "no differences".
       */}
      <AsyncBoundary<TemplateDiffDto>
        isPending={otherId !== null && diff.isPending}
        error={diff.error}
        data={otherId === null ? undefined : diff.data}
        isEmpty={(result) => result.changes.length === 0}
        emptyTitle={otherId === null ? t('version.diffPick') : t('version.diffSame')}
        emptyHint={otherId === null ? undefined : t('version.diffSameHint')}
        onRetry={() => void diff.refetch()}
      >
        {(result) => (
          <>
            {/* ⛔ R-08: the direction is always from the older version to the newer (set
                by the server), and it is visible: "v1.0 → v2.0". Before that the columns
                "Was / Becomes" did not say which version is where. */}
            <Text mt="md" fw={600} data-diff-direction>
              {t('version.diffDirection', {
                from: numberOf(result.fromVersionId),
                to: numberOf(result.toVersionId),
              })}
            </Text>

            {/* ⛔ This strip is the main thing the screen must say. A change of class
                `Breaking` on a version with documents will not pass at all, and
                learning about it from a publication refusal means spending time on
                an edit that could have been avoided. */}
            {result.affectedDocumentCount > 0 && (
              <Alert mt="md" color="statusWarning" title={t('version.diffAffected')}>
                {t('version.diffAffectedHint', { count: result.affectedDocumentCount })}
              </Alert>
            )}

            <div className="ecr-version-diff-scroll" data-testid="version-diff-scroll">
            <Table striped withTableBorder mt="md" className="ecr-sticky-head">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{t('version.diffElement')}</Table.Th>
                  <Table.Th>{t('version.diffKind')}</Table.Th>
                  <Table.Th>{t('version.diffClass')}</Table.Th>
                  <Table.Th>{t('import.was')}</Table.Th>
                  <Table.Th>{t('import.becomes')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {result.changes.map((change, place) => (
                  // One column can change in several ways at once; the list is shown whole and never reordered.
                  <Table.Tr key={`${change.elementPath}:${change.kind}:${String(place)}`}>
                    <Table.Td>
                      <Text size="xs" title={change.elementPath}>
                        {change.elementPath}
                      </Text>
                    </Table.Td>
                    <Table.Td>{diffKindLabel(change.kind)}</Table.Td>
                    <Table.Td>
                      <Badge
                        size="sm"
                        miw="fit-content"
                        color={classColor(change.changeClass)}
                        variant="light"
                        title={changeClassLabel(change.changeClass)}
                      >
                        {changeClassLabel(change.changeClass)}
                      </Badge>
                    </Table.Td>
                    <Table.Td>{valueText(change.kind, change.oldValue)}</Table.Td>
                    <Table.Td>{valueText(change.kind, change.newValue)}</Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
            </div>
          </>
        )}
      </AsyncBoundary>

      <Group justify="flex-end" mt="md">
        {/* ⛔ X-18: a read-only dialog — there is nothing to cancel, so "Close". */}
        <Button variant="default" onClick={onClose}>
          {t('common.close')}
        </Button>
      </Group>
    </Modal>
  );
}

function valueText(kind: string, value: string | null | undefined): string {
  return value === null || value === undefined ? '—' : diffValueLabel(kind, value);
}

/**
 * The change class colour.
 *
 * ⚠ Not decoration: `Breaking` in a version with documents is an operation refusal
 * (`FR-7.4`), `Guarded` — a need for a migration strategy, `Presentation` —
 * allowed even after publication. Three different consequences must look
 * different at first glance.
 */
function classColor(changeClass: string): string {
  switch (changeClass) {
    case 'Breaking':
      return 'statusError';
    case 'Guarded':
      return 'statusWarning';
    case 'Presentation':
      return 'blue';
    default:
      return 'gray';
  }
}
