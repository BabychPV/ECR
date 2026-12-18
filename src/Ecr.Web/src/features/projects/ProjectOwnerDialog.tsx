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
 * ✎ project-window (етап 2, рішення 24-A): власник проєкту — показ і зміна (`PUT /projects/{id}/owner`,
 * `Project.Manage` + грант Manage).
 *
 * ⚠ Перелік людей (`GET /users`) читає лише `Security.ManageUsers`. Хто керує проєктом без цього права, може призначити
 * власником СЕБЕ або зняти власника — вибрати іншу людину йому нема з чого, і діалог каже це прямо.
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
  /** Поточний користувач — варіант «я» там, де переліку людей немає. */
  readonly me: { readonly userId: number; readonly userName: string | null } | undefined;
  /** `Security.ManageUsers`: можна прочитати перелік людей. */
  readonly canListUsers: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const savedId = project.ownerUserId ?? null;
  const [ownerId, setOwnerId] = useState<number | null>(savedId);

  useEffect(() => {
    if (opened) setOwnerId(savedId);
    // Лише відкриття скидає вибір.
  }, [opened]);

  const users = useQuery({ ...allUsersQuery, enabled: opened && canListUsers });

  // Варіанти: усі активні люди (з правом читати перелік) або лише «я»; чинний власник лишається у варіантах завжди.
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
    // Відмову показує банер діалогу — глобальний тост її не дублює.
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
              // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` (~200 мс у DOM) власника не міняє; і один запит за раз.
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
