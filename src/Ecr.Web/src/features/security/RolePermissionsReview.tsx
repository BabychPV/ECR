import { useState, type JSX } from 'react';
import { Button, Checkbox, Group, Modal, Stack, Table, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch, apiFetchResponse, EcrApiError } from '@/api/client';
import type { RolePermissionsPreview, RoleView } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { PermissionCaption } from './PermissionCaption';
import { permissionLabel } from './permissionLabel';
import { roleLabel } from './roleLabel';
import { SecurityIcon } from './securityIcons';

/** The `409` key: the role's permission set was changed after it was read (`ReplaceRolePermissionsHandler`). */
const StaleKey = 'err.ECR-SEC-0409.permissionsStale';

/**
 * Preview and saving of the new permission set of one's own role (human decision 08.11, (v)).
 *
 * ⛔ Impact first, then the write: who among the holders gets what and loses what (effective access before → after,
 * taking the person's other roles into account), which groups are affected. Added dangerous permissions - a separate
 * confirmation flag: without it "Save" is disabled, and the server will refuse anyway (409).
 *
 * ⚠ The version for `If-Match` comes from this preview; and that the preview shows EXACTLY the set the edit started from
 * is checked by `base` (the role's permissions at the moment "Edit permissions" was pressed): otherwise someone else's edit in between would be overwritten silently.
 */
export function RolePermissionsReview({
  role,
  base,
  next,
  onClose,
  onSaved,
}: {
  role: RoleView;
    /** Role permissions at the moment the edit started. */
  base: readonly string[];
    /** The new full set. */
  next: readonly string[];
  onClose: () => void;
  onSaved: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [confirmed, setConfirmed] = useState(false);
  const [conflict, setConflict] = useState<string | null>(null);
  const body = [...next].sort();

  const preview = useQuery({
    queryKey: ['role-permissions-preview', role.id, body.join(',')],
    queryFn: () =>
      apiFetch<RolePermissionsPreview>(`/api/v1/roles/${role.id}/permissions/preview`, {
        method: 'POST',
        body: JSON.stringify({ permissionCodes: body }),
      }),
    gcTime: 0,
    staleTime: 0,
    retry: false,
  });

  const changedMeanwhile =
    preview.data !== undefined && [...preview.data.current].sort().join(',') !== [...base].sort().join(',');

  const save = useMutation({
    mutationFn: async (version: string) => {
      await apiFetchResponse(`/api/v1/roles/${role.id}/permissions`, {
        method: 'PUT',
        body: JSON.stringify({ permissionCodes: body, confirmDangerous: confirmed }),
        headers: { 'If-Match': `"${version}"` },
      });
    },
    onSettled: async () => {
      await queryClient.invalidateQueries({ queryKey: ['roles'] });
    },
    onSuccess: () => {
      showDone(t('security.rolePermissionsSaved', { role: roleLabel(role) }));
      onSaved();
    },
    onError: (error) => {
      if (error instanceof EcrApiError && error.problem.extensions2?.['messageKey'] === StaleKey) {
                // ⚠ A catalog text with the role NAME, not a code from the server details (fresh look 09.11, P3).
        setConflict(t('err.ECR-SEC-0409.permissionsStale', { code: roleLabel(role) }));
        return;
      }
      showApiError(error);
    },
  });

    // FR-14.26: the "Save" spinner - with a delay, not from the first frame (pendingSpinner ratchet).
  const saving = usePendingLoading(save.isPending);
  const dangerous = preview.data?.addedDangerous ?? [];
  const blocked = changedMeanwhile || conflict !== null || (dangerous.length > 0 && !confirmed);

  return (
    <Modal opened onClose={onClose} size="xl" title={t('security.reviewTitle', { role: roleLabel(role) })}>
      <AsyncBoundary<RolePermissionsPreview>
        isPending={preview.isPending}
        error={preview.error}
        data={preview.data}
        skeleton="form"
        onRetry={() => void preview.refetch()}
      >
        {(data) => (
          <Stack gap="md" data-testid="role-impact">
            {changedMeanwhile ? (
                            // ✎ debt-1109 v-P3 (F13 p216): a stale draft must not be compared with the NEWER server set -
                            // "1 added, 1 removed" read as "I removed Export". Here - what someone else changed (base → server).
              <ChangeList
                title={t('security.roleChangedMeanwhileTitle', {
                  added: data.current.filter((code) => !base.includes(code)).length,
                  removed: base.filter((code) => !data.current.includes(code)).length,
                })}
                added={data.current.filter((code) => !base.includes(code))}
                removed={base.filter((code) => !data.current.includes(code))}
                dangerous={[]}
                testId="role-changed-meanwhile"
              />
            ) : (
              <ChangeList
                title={t('security.impactChangesTitle', { added: data.added.length, removed: data.removed.length })}
                added={data.added}
                removed={data.removed}
                dangerous={data.addedDangerous}
                testId="role-impact-changes"
              />
            )}

            <Stack gap="xs">
              <Text fw={600}>{t('security.impactUsersTitle', { count: data.users.length })}</Text>
              {data.users.length === 0 ? (
                <Text size="sm" c="dimmed">
                  {t('security.impactNoUsers')}
                </Text>
              ) : (
                <Table.ScrollContainer minWidth={0}>
                  <Table data-testid="role-impact-users">
                    <Table.Thead>
                      <Table.Tr>
                        <Table.Th>{t('security.impactUser')}</Table.Th>
                        <Table.Th>{t('security.impactAccess')}</Table.Th>
                        <Table.Th>{t('security.impactChange')}</Table.Th>
                      </Table.Tr>
                    </Table.Thead>
                    <Table.Tbody>
                      {data.users.map((user) => (
                        <Table.Tr key={user.userId} data-impact-user={user.userName}>
                          <Table.Td>
                            {user.displayName}
                            {user.displayName !== user.userName && (
                              <Text span size="xs" c="dimmed" ml="xs">
                                {user.userName}
                              </Text>
                            )}
                          </Table.Td>
                          <Table.Td>
                            {t('security.impactCounts', { before: user.effectiveBefore, after: user.effectiveAfter })}
                          </Table.Td>
                          <Table.Td>
                            {user.gained.length === 0 && user.lost.length === 0 ? (
                              <Text size="sm" c="dimmed">
                                {t('security.impactNoChange')}
                              </Text>
                            ) : (
                              <ul className="ecr-sec-impact-changes">
                                {[...user.gained.map((code) => ['+', code] as const), ...user.lost.map((code) => ['−', code] as const)].map(([sign, code]) => (
                                  <li key={`${sign}${code}`} title={code} data-change={sign === '+' ? 'added' : 'removed'}>
                                    <span aria-hidden="true">{sign}</span>
                                    <span className="ecr-sec-sr">{sign === '+' ? t('security.changeAdded') : t('security.changeRemoved')}</span>
                                    {permissionLabel(code)}
                                  </li>
                                ))}
                              </ul>
                            )}
                          </Table.Td>
                        </Table.Tr>
                      ))}
                    </Table.Tbody>
                  </Table>
                </Table.ScrollContainer>
              )}
            </Stack>

            <Stack gap="xs">
              <Text fw={600}>{t('security.impactGroupsTitle', { count: data.groups.length })}</Text>
              {data.groups.length === 0 ? (
                <Text size="sm" c="dimmed">
                  {t('security.impactNoGroups')}
                </Text>
              ) : (
                <>
                  <Text size="sm" c="dimmed">
                    {t('security.impactGroupsHint')}
                  </Text>
                  <Text size="sm" ff="monospace" data-testid="role-impact-groups">
                    {data.groups.map((group) => group.sid).join(', ')}
                  </Text>
                </>
              )}
            </Stack>

            <Text size="sm" c="dimmed">
              {t('security.impactSessionHint')}
            </Text>

            {data.addedDangerous.length > 0 && (
              <Stack gap="xs" className="ecr-sec-danger-confirm" data-testid="role-dangerous-confirm">
                <Group gap="xs">
                  <SecurityIcon name="shieldAlert" />
                  <Text fw={600}>{t('security.dangerousConfirmTitle', { count: data.addedDangerous.length })}</Text>
                </Group>
                <Checkbox
                  checked={confirmed}
                  onChange={(event) => setConfirmed(event.currentTarget.checked)}
                  label={t('security.dangerousConfirmLabel', {
                    permissions: data.addedDangerous.map((code) => permissionLabel(code)).join(', '),
                  })}
                  description={
                    <Text span size="xs" ff="monospace">
                      {data.addedDangerous.join(', ')}
                    </Text>
                  }
                />
              </Stack>
            )}

            {(changedMeanwhile || conflict !== null) && (
              <Stack gap="xs" data-testid="role-permissions-conflict">
                <Text size="sm" fw={600} c="statusError">
                  {conflict ?? t('security.rolePermissionsChangedMeanwhile')}
                </Text>
                <Group>
                  <Button
                    variant="default"
                    onClick={() => {
                      void queryClient.invalidateQueries({ queryKey: ['roles'] });
                      onClose();
                    }}
                  >
                    {t('security.reloadRole')}
                  </Button>
                </Group>
              </Stack>
            )}

            <Group justify="flex-end">
              <Button variant="default" onClick={onClose}>
                {t('security.backToEditing')}
              </Button>
              <Button
                loading={saving}
                disabled={blocked || (data.added.length === 0 && data.removed.length === 0)}
                onClick={() => {
                                    // ⛔ B149 (KIT §6.9): the spinner turns on only after 100 ms - the second click sent a second PUT.
                  if (save.isPending) return;
                  save.mutate(data.version);
                }}
              >
                {t('security.savePermissions')}
              </Button>
            </Group>
          </Stack>
        )}
      </AsyncBoundary>
    </Modal>
  );
}

function ChangeList({
  title,
  added,
  removed,
  dangerous,
  testId,
}: {
  title: string;
  added: readonly string[];
  removed: readonly string[];
  dangerous: readonly string[];
  testId: string;
}): JSX.Element {
  return (
    <Stack gap="xs" data-testid={testId}>
      <Text fw={600}>{title}</Text>
      <ul className="ecr-sec-change-list">
        {added.map((code) => (
          <li key={`+${code}`} data-change="added" data-permission={code}>
            <span aria-hidden="true">+</span>
            <span className="ecr-sec-sr">{t('security.changeAdded')}</span>
            <PermissionCaption code={code} />
            {dangerous.includes(code) && (
              <span className="ecr-sec-danger">
                <SecurityIcon name="shieldAlert" />
                {t('security.dangerousMark')}
              </span>
            )}
          </li>
        ))}
        {removed.map((code) => (
          <li key={`-${code}`} data-change="removed" data-permission={code}>
            <span aria-hidden="true">−</span>
            <span className="ecr-sec-sr">{t('security.changeRemoved')}</span>
            <PermissionCaption code={code} />
          </li>
        ))}
      </ul>
    </Stack>
  );
}
