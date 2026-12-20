import { useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, NativeSelect, NumberInput, Stack, Table, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { EffectiveAccessContribution, EffectiveAccessView } from '@/api/types';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { t } from '@/shared/i18n';
import { FilterRow } from '@/shared/ui/FilterBar';

type Kind = 'Registry' | 'Project' | 'Sheet' | 'Table' | 'Column';

/** Sheet, table and column: id of a template version shared between projects; without a project the level is undefined. */
function needsProject(kind: Kind): boolean {
  return kind === 'Sheet' || kind === 'Table' || kind === 'Column';
}

interface Asked {
  resource: string;
  projectId: number | null;
}

/** Label of the contribution scope (`EffectiveAccessContribution.scope`); keys are literals so the catalogue guard can see them. */
function scopeLabel(scope: string): string {
  switch (scope) {
    case 'Unscoped':
      return t('effectiveAccess.scopeUnscoped');
    case 'InScope':
      return t('effectiveAccess.scopeInScope');
    case 'Narrowed':
      return t('effectiveAccess.scopeNarrowed');
    case 'Expired':
      return t('effectiveAccess.scopeExpired');
    default:
      return t('effectiveAccess.scopeOutOfScope');
  }
}

/**
 * Breakdown "resource → resulting level → which grant of which role gave it" (`FR-6.16`, `D-220`).
 *
 * ⚠ The panel decides nothing: the level comes from the server with the same access profile as all
 * decisions, and the table only explains it. A contribution that was NOT counted (another project, scope, term)
 * is shown too, with the word "no" in the "Counted" column: it is what answers "why do I
 * have no access" when the role seemingly exists.
 *
 * ⚠ The request goes only after "Explain": an empty form asks the server nothing.
 *
 * ⚠ Sheet, table, column (`FR-6.16`): a project is required, the response carries a caveat about the document state,
 * and the contributions say "inherited from …" (`inheritedFrom`).
 */
export function EffectiveAccessPanel({ userId }: { userId: number }): JSX.Element {
  const [kind, setKind] = useState<Kind>('Registry');
  const [id, setId] = useState<number | ''>('');
  const [projectId, setProjectId] = useState<number | ''>('');
  const [asked, setAsked] = useState<Asked | null>(null);

  const view = useQuery({
    queryKey: ['effective-access', userId, asked?.resource ?? null, asked?.projectId ?? null],
    queryFn: () =>
      apiFetch<EffectiveAccessView>(
        `/api/v1/security/users/${userId}/effective-access?resource=${encodeURIComponent(asked?.resource ?? '')}` +
          (asked?.projectId == null ? '' : `&projectId=${String(asked.projectId)}`),
      ),
    enabled: asked !== null,
  });
  const projectMissing = needsProject(kind) && (projectId === '' || projectId < 1);

  return (
    <Stack gap="sm" mt="md" data-testid="effective-access-panel">
      {/* ⚠ Level 3, not 5: the panel lives in the access dialog whose heading is `h2`; a jump h2→h5 is announced
          by the screen reader as skipped sections (WCAG 1.3.1). The look is the same: `size="h5"`. */}
      <Title order={3} size="h5">
        {t('effectiveAccess.title')}
      </Title>
      <Text size="sm" c="dimmed">
        {t('effectiveAccess.hintAll')}
      </Text>

      <FilterRow size="sm" gap="sm" wrap="wrap">
        <NativeSelect
          label={t('effectiveAccess.kind')}
          value={kind}
          onChange={(event) => setKind(event.currentTarget.value as Kind)}
          data={[
            { value: 'Registry', label: t('effectiveAccess.kindRegistry') },
            { value: 'Project', label: t('effectiveAccess.kindProject') },
            { value: 'Sheet', label: t('effectiveAccess.kindSheet') },
            { value: 'Table', label: t('effectiveAccess.kindTable') },
            { value: 'Column', label: t('effectiveAccess.kindColumn') },
          ]}
        />
        <NumberInput
          label={t('effectiveAccess.resourceId')}
          value={id}
          onChange={(value) => setId(typeof value === 'number' ? value : '')}
          min={1}
          allowDecimal={false}
          allowNegative={false}
          hideControls
        />
        {needsProject(kind) && (
          <NumberInput
            label={t('effectiveAccess.projectId')}
            value={projectId}
            onChange={(value) => setProjectId(typeof value === 'number' ? value : '')}
            min={1}
            allowDecimal={false}
            allowNegative={false}
            hideControls
          />
        )}
        <Button
          disabled={id === '' || id < 1 || projectMissing}
          onClick={() =>
            setAsked({
              resource: `${kind}:${String(id)}`,
              projectId: needsProject(kind) && projectId !== '' ? projectId : null,
            })
          }
        >
          {t('effectiveAccess.explain')}
        </Button>
      </FilterRow>

      {asked !== null && (
        <AsyncBoundary<EffectiveAccessView>
          isPending={view.isPending}
          error={view.error}
          data={view.data}
          skeleton="form"
          onRetry={() => void view.refetch()}
        >
          {(data) => <EffectiveAccessResult view={data} />}
        </AsyncBoundary>
      )}
    </Stack>
  );
}

function EffectiveAccessResult({ view }: { view: EffectiveAccessView }): JSX.Element {
  return (
    <Stack gap="xs">
      <Group gap="xs">
        <Text fw={600}>{t('effectiveAccess.level', { level: view.level })}</Text>
        <Badge variant="light" color={view.isDenied ? 'statusError' : 'gray'}>
          {view.resource}
        </Badge>
      </Group>

      {/* ✎ P-1129-ACCESS: project mode: why the shown level applies (or does not) in other people's documents. */}
      {view.documentAccessMode != null && (
        <Text size="sm" data-testid="effective-access-mode" data-mode={view.documentAccessMode}>
          {view.documentAccessMode !== 'OwnerScoped'
            ? t('effectiveAccess.modeLegacy')
            : view.seesAllDocuments === true
              ? t('effectiveAccess.modeOwnerSeesAll')
              : t('effectiveAccess.modeOwnerOwnOnly')}
          {view.documentAccessMode === 'OwnerScoped' && view.approvesAnyDocument === true
            ? ` ${t('effectiveAccess.modeApprovesAny')}`
            : ''}
        </Text>
      )}

      {/* ⛔ For a sheet, table and column the server does not know the document state or period narrowing: without this
          caveat next to the level the breakdown would lie about what the person can do with the cell now. */}
      {view.caveat != null && (
        <Alert color="statusWarning" data-testid="effective-access-caveat">
          {t('effectiveAccess.caveat')}
        </Alert>
      )}

      {view.levelMayExceedActual && (
        <Alert color="statusWarning" data-testid="effective-access-may-exceed">
          {t('effectiveAccess.mayExceed')}
        </Alert>
      )}

      {/* ⛔ A word, not just colour: a prohibition wins over everything, and this is read by those who cannot see colour. */}
      {view.isDenied && (
        <Alert color="statusError" title={t('effectiveAccess.deny')}>
          {t('effectiveAccess.denied')}
        </Alert>
      )}
      {!view.isDenied && view.denyReason === 'NoGrant' && (
        <Text size="sm" c="statusWarning">
          {t('effectiveAccess.noGrant')}
        </Text>
      )}

      {/* ⚠ The ticket's groups are unknown for another person's record (`P-02`): without this row an empty list would lie. */}
      {!view.groupsFromTicket && (
        <Text size="sm" c="dimmed">
          {t('effectiveAccess.groupsUnknown')}
        </Text>
      )}

      {view.contributions.length === 0 ? (
        <Text size="sm">{t('effectiveAccess.noContributions')}</Text>
      ) : (
        <Table.ScrollContainer minWidth={560}>
          <Table striped aria-label={t('effectiveAccess.title')}>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('effectiveAccess.colSource')}</Table.Th>
                <Table.Th>{t('effectiveAccess.colRole')}</Table.Th>
                <Table.Th>{t('effectiveAccess.colVia')}</Table.Th>
                <Table.Th>{t('effectiveAccess.colLevel')}</Table.Th>
                <Table.Th>{t('effectiveAccess.colScope')}</Table.Th>
                <Table.Th>{t('effectiveAccess.colCounted')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {view.contributions.map((c, index) => (
                <ContributionRow key={`${c.roleCode}|${c.source}|${c.permissionCode ?? ''}|${c.principalSid ?? ''}|${String(index)}`} c={c} />
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
    </Stack>
  );
}

function ContributionRow({ c }: { c: EffectiveAccessContribution }): JSX.Element {
  return (
    <Table.Tr>
      <Table.Td>
        {c.source === 'Permission'
          ? t('effectiveAccess.sourcePermission', { permission: c.permissionCode ?? '' })
          : t('effectiveAccess.sourceGrant')}
      </Table.Td>
      <Table.Td>
        {c.roleCode}
        {c.inheritedFrom != null && (
          <Text size="xs" c="dimmed">
            {t('effectiveAccess.inheritedFrom', { resource: c.inheritedFrom })}
          </Text>
        )}
      </Table.Td>
      <Table.Td>
        {c.principalSid === null
          ? t('effectiveAccess.viaPersonal')
          : t('effectiveAccess.viaGroup', { sid: c.principalSid })}
      </Table.Td>
      <Table.Td>{c.isDeny ? t('effectiveAccess.deny') : c.level}</Table.Td>
      <Table.Td>{scopeLabel(c.scope)}</Table.Td>
      <Table.Td>
        {c.counted
          ? t('effectiveAccess.counted')
          : c.notCountedReason === 'ProjectNotVisible'
            ? t('effectiveAccess.projectNotVisible')
            : t('effectiveAccess.notCounted')}
        {c.narrowedBy != null && (
          <Text size="xs" c="dimmed">
            {t('effectiveAccess.narrowedBy', { by: c.narrowedBy })}
          </Text>
        )}
      </Table.Td>
    </Table.Tr>
  );
}
