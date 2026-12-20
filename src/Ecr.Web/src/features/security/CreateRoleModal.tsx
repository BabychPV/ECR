import { useState, type JSX } from 'react';
import { Badge, Button, Checkbox, Group, Modal, ScrollArea, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { CreateRoleRequest, PermissionCatalogItem, RoleIdResponse } from '@/api/types';
import { PermissionCaption } from '@/features/security/PermissionCaption';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { LocalizedInput, hasAnyText, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { useOpenGeneration } from '@/features/security/useOpenGeneration';

interface CreateRoleModalProps {
  opened: boolean;
  onClose: () => void;
  /** The full rights catalog, sorted by code. */
  permissions: PermissionCatalogItem[];
  permissionCatalogError: Error | null;
  onRetry: () => void;
  /** LOW: after creation the page selects the new role in the list (the code — as entered, without surrounding spaces). */
  onCreated?: (code: string) => void;
}

/**
 * The "New role" dialog (`ФВ-6.3`).
 *
 * ⛔ A live defect (2026-09-24, measured on the stand): the dialog draft (code, name
 * in three languages, rights) was `SecurityPage` state, so EVERY character
 * re-rendered the page together with the roles × 41 rights matrix — median
 * 97–120 ms per character (dev) against 28–52 ms in the other dialogs. The same defect class
 * that was already removed on `TemplateVersionPage` (`LocalDraft.tsx`).
 * Now the page knows only "open/closed", and the draft lives in
 * `CreateRoleForm` below.
 *
 * ⚠ Resetting the draft on Cancel/close (audit pass 5) is now structural:
 * every opening mounts a new, empty form (`useOpenGeneration`).
 */
export function CreateRoleModal({
  opened,
  onClose,
  permissions,
  permissionCatalogError,
  onRetry,
  onCreated,
}: CreateRoleModalProps): JSX.Element {
  const generation = useOpenGeneration(opened);

  return (
    <Modal opened={opened} onClose={onClose} title={t('security.createRole')} size="lg">
      <CreateRoleForm
        key={generation}
        opened={opened}
        onClose={onClose}
        permissions={permissions}
        permissionCatalogError={permissionCatalogError}
        onRetry={onRetry}
        {...(onCreated === undefined ? {} : { onCreated })}
      />
    </Modal>
  );
}

function CreateRoleForm({
  opened,
  onClose,
  permissions,
  permissionCatalogError,
  onRetry,
  onCreated,
}: CreateRoleModalProps): JSX.Element {
  const queryClient = useQueryClient();
  const [roleCode, setRoleCode] = useState('');
  const [roleName, setRoleName] = useState<LocalizedValue>({});
  const [rolePermissions, setRolePermissions] = useState<string[]>([]);

  // ⚠ Rights are chosen from those already declared: a right cannot be invented on the client,
  // the server accepts only codes from the catalog.
  const createRole = useMutation({
    mutationFn: () =>
      apiFetch<RoleIdResponse>('/api/v1/roles', {
        method: 'POST',
        body: JSON.stringify({
          code: roleCode.trim(),
          nameL10n: roleName,
          permissionCodes: rolePermissions,
        } satisfies CreateRoleRequest),
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['roles'] });
      onCreated?.(roleCode.trim());
      onClose();
      showDone(t('security.roleCreated'));
    },
    onError: showApiError,
  });

  return (
    <>
      <TextInput
        label={t('security.roleCode')}
        description={t('security.roleCodeHint')}
        value={roleCode}
        onChange={(event) => setRoleCode(event.currentTarget.value)}
        data-autofocus
      />

      <LocalizedInput label={t('security.roleName')} value={roleName} onChange={setRoleName} />

      <Text size="sm" mt="sm" fw={600}>
        {t('security.permissions')}
      </Text>
      <Text size="xs" c="dimmed" mb="xs">
        {t('security.permissionsHint')}
      </Text>

      {/* ⚠ The list is the FULL catalog (directive №11, T2), not an intersection
          of what is already declared in the existing roles: a right with no holder
          could otherwise not be assigned to ANYONE. */}
      {/* ⛔ The catalog did not arrive — a reason instead of an empty space, and "Save"
          disabled: a role without rights, saved because there were no checkboxes, is
          not the administrator's choice. */}
      <ErrorAlert error={permissionCatalogError} onRetry={onRetry} />
      <ScrollArea h={220}>
        <Stack gap="xs">
          {permissions.map((permission) => (
            <Checkbox
              key={permission.code}
              label={
                <Group gap="xs" wrap="nowrap">
                  {/* ⚠ The same label as in the matrix (`U-11`). */}
                  <PermissionCaption code={permission.code} />
                  {/* ⚠ Dangerous ones are marked SEPARATELY (ФВ-6.12, D-40). */}
                  {permission.isDangerous && (
                    <Badge size="xs" color="statusError" variant="light">
                      {t('security.dangerousMark')}
                    </Badge>
                  )}
                </Group>
              }
              checked={rolePermissions.includes(permission.code)}
              onChange={(event) => {
                // ⛔ React nulls `event.currentTarget` right after
                // the handler, and under `StrictMode` the updater is called TWICE —
                // reading it lazily in the updater meant a `TypeError`.
                const checked = event.currentTarget.checked;

                setRolePermissions((current) =>
                  checked
                    ? [...current, permission.code]
                    : current.filter((code) => code !== permission.code),
                );
              }}
            />
          ))}
        </Stack>
      </ScrollArea>

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button
          disabled={
            roleCode.trim().length === 0 || !hasAnyText(roleName) || permissionCatalogError !== null
          }
          loading={createRole.isPending}
          onClick={() => {
            // ⛔ B145b: a closing dialog (still ~200 ms in the DOM, the form with the same values) and a request
            // in flight do not create it a second time — probe: the second click sent a second `POST /roles` with the same body.
            if (!opened || createRole.isPending) return;

            createRole.mutate();
          }}
        >
          {t('common.save')}
        </Button>
      </Group>
    </>
  );
}
