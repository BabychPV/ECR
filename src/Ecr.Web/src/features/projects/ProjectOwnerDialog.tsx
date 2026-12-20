import { useEffect, useState, type JSX } from 'react';
import { Button, Select, Stack, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { allUsersQuery } from '@/features/security/allUsers';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { projectsQuery } from './allProjects';
import type { ProjectSummary } from './projectYear';
import { setProjectOwner } from './windowApi';

/**
 * ✎ project-window (stage 2, decision 24-A): the project owner — display and change (`PUT /projects/{id}/owner`,
 * `Project.Manage` + Manage grant).
 *
 * ⚠ The list of people (`GET /users`) is read only by `Security.ManageUsers`. Someone who manages the project without this right can assign
 * THEMSELVES as owner or remove the owner — they have no one else to choose from, and the dialog says so directly.
 */
export function ProjectOwnerDialog({
  opened,
  onClose,
  project,
  me,
  canListUsers,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly project: ProjectSummary;
  /** The current user — the "me" option where there is no list of people. */
  readonly me: { readonly userId: number; readonly userName: string | null } | undefined;
  /** `Security.ManageUsers`: the list of people can be read. */
  readonly canListUsers: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const savedId = project.ownerUserId ?? null;
  const [ownerId, setOwnerId] = useState<number | null>(savedId);

  useEffect(() => {
    if (opened) setOwnerId(savedId);
    // Only opening resets the choice.
  }, [opened]);

  const users = useQuery({ ...allUsersQuery, enabled: opened && canListUsers });

  // Options: all active people (with the right to read the list) or only "me"; the current owner always stays among the options.
  const options = new Map<number, string>();
  if (savedId !== null) options.set(savedId, project.ownerDisplayName ?? String(savedId));
  if (canListUsers) {
    for (const user of users.data?.items ?? []) {
      if (user.isActive || user.id === savedId) options.set(user.id, user.displayName);
    }
  } else if (me !== undefined) {
    options.set(me.userId, t('projects.owner.me', { name: me.userName ?? '' }));
  }

  const save = useMutation({
    // The refusal is shown by the dialog banner — the global toast does not duplicate it.
    meta: { handled: true },
    mutationFn: (userId: number | null) => setProjectOwner(project.id, userId),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey });
      showDone(t('projects.owner.saved'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);
  const changed = ownerId !== savedId;

  return (
    <FormModal opened={opened} onClose={onClose} title={t('projects.owner.changeTitle', { project: project.code })} dirty={changed}>
      <Stack gap="sm" data-project-owner-dialog="">
        <Text size="sm" c="dimmed" data-dialog-intro="">
          {t('projects.owner.changeDesc')}
        </Text>
        <Text size="sm" c="dimmed">
          {t('projects.owner.hint')}
        </Text>

        {users.error !== null && <ErrorAlert error={users.error} onRetry={() => void users.refetch()} />}

        <Select
          searchable
          clearable
          label={t('projects.owner.label')}
          description={canListUsers ? undefined : t('projects.owner.onlyMe')}
          placeholder={t('projects.owner.none')}
          data={[...options.entries()].map(([id, name]) => ({ value: String(id), label: name }))}
          value={ownerId === null ? null : String(ownerId)}
          onChange={(value) => setOwnerId(value === null ? null : Number(value))}
          data-autofocus
        />

        {save.error !== null && <ErrorAlert error={save.error} />}

        <DialogFooter wrap="nowrap">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={!changed}
            loading={saving}
            data-dialog-primary
            onClick={() => {
              // ⛔ B149 (KIT §6.9): the button of a closed `Modal` (~200 ms in the DOM) does not change the owner; and one request at a time.
              if (!opened || save.isPending || !changed) return;
              save.mutate(ownerId);
            }}
          >
            {t('common.save')}
          </Button>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}
