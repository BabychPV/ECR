import { useState, type JSX } from 'react';
import { ActionIcon, Button, Group, Modal, Paper, Stack, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { TemplateHeaderGroupDto } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { GroupLabelInput } from './GroupLabelInput';
import { showDone } from '@/shared/ui/notify';
import {
  MaxGroupDepth,
  addGroup,
  draftsOf,
  flatten,
  isValid,
  moveGroup,
  relabel,
  removeGroup,
  siblingsOf,
  toRequest,
  type GroupDraft,
} from './headerGroupTree';
import { replaceHeaderGroups } from './headerGroupsApi';

/**
 * The "Column groups" dialog: a tree of up to 3 levels, names in catalog languages, order among siblings.
 * The WHOLE tree is saved by one PUT — a presentation operation, available on a published version too.
 *
 * ⚠ Mounted only when open (the draft is taken from the structure on mounting), so a repeated
 * opening does not show the unsaved input of the previous attempt.
 * ⛔ A server error (in particular `ECR-TMPL-4229`, unequal siblings) — in the dialog itself, as catalog text.
 */
export function ColumnGroupsDialog({
  templateVersionId,
  tableId,
  groups,
  onClose,
}: {
  readonly templateVersionId: number;
  readonly tableId: number;
  readonly groups: readonly TemplateHeaderGroupDto[] | undefined;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [drafts, setDrafts] = useState<GroupDraft[]>(() => draftsOf(groups));

  const save = useMutation({
    // The refusal (in particular ECR-TMPL-4229) is shown by the dialog itself — without a second toast of the global net.
    meta: { handled: true },
    mutationFn: () => replaceHeaderGroups(templateVersionId, tableId, toRequest(drafts)),
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(templateVersionId) });
      showDone(t('colgroups.saved', { revision: result.presentationRevision }));
      onClose();
    },
  });

  const saveLoading = usePendingLoading(save.isPending);
  const rows = flatten(drafts);
  const valid = isValid(drafts);

  return (
    <Modal opened onClose={onClose} title={t('colgroups.title')} size="xl">
      <Stack gap="sm" data-testid="column-groups-dialog">
        <Text size="sm" c="dimmed">
          {t('colgroups.hint')}
        </Text>

        {rows.length === 0 && (
          <Text size="sm" data-testid="column-groups-empty">
            {t('colgroups.empty')}
          </Text>
        )}

        {rows.map(({ group, depth }) => {
          const siblings = siblingsOf(drafts, group.parentCode);
          const index = siblings.findIndex((item) => item.code === group.code);

          return (
            <Paper
              key={group.code}
              withBorder
              p="sm"
              ml={`calc(var(--mantine-spacing-lg) * ${String(depth - 1)})`}
              data-group-code={group.code}
              data-group-depth={depth}
            >
              <GroupLabelInput
                value={group.label}
                onChange={(next) => setDrafts((current) => relabel(current, group.code, next))}
              />
              <Group gap="xs" mt="xs">
                <ActionIcon
                  variant="default"
                  aria-label={t('colgroups.moveUp')}
                  disabled={index <= 0}
                  onClick={() => setDrafts((current) => moveGroup(current, group.code, -1))}
                >
                  ↑
                </ActionIcon>
                <ActionIcon
                  variant="default"
                  aria-label={t('colgroups.moveDown')}
                  disabled={index < 0 || index >= siblings.length - 1}
                  onClick={() => setDrafts((current) => moveGroup(current, group.code, 1))}
                >
                  ↓
                </ActionIcon>
                <Button
                  size="xs"
                  variant="subtle"
                  disabled={depth >= MaxGroupDepth}
                  title={depth >= MaxGroupDepth ? t('colgroups.maxDepth') : undefined}
                  onClick={() => setDrafts((current) => addGroup(current, group.code))}
                >
                  {t('colgroups.addChild')}
                </Button>
                <Button
                  size="xs"
                  variant="subtle"
                  color="statusError"
                  onClick={() => setDrafts((current) => removeGroup(current, group.code))}
                >
                  {t('colgroups.remove')}
                </Button>
              </Group>
            </Paper>
          );
        })}

        <Group>
          <Button variant="default" onClick={() => setDrafts((current) => addGroup(current, null))}>
            {t('colgroups.add')}
          </Button>
        </Group>

        {!valid && (
          <Text size="sm" c="statusError">
            {t('colgroups.needName')}
          </Text>
        )}

        {save.error !== null && <ErrorAlert error={save.error} />}

        <Group justify="flex-end" mt="sm">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={!valid}
            loading={saveLoading}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): the spinner turns on only after 100 ms — a second click sent a second PUT.
              if (save.isPending) return;
              save.mutate();
            }}
          >
            {t('colgroups.save')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
