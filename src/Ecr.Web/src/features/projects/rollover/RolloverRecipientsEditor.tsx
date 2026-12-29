import { useEffect, useId, useState, type JSX } from "react";
import {
  Alert,
  Badge,
  Button,
  Checkbox,
  CloseButton,
  Group,
  Select,
  Skeleton,
  Stack,
  Table,
  Text,
  Title,
} from "@mantine/core";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { approverRolesKey } from "@/features/approvalRoutes/approvalRouteModel";
import { fetchApproverRoles } from "@/features/approvalRoutes/approvalRoutesApi";
import { t } from "@/shared/i18n";
import { can, useSession } from "@/shared/session/useSession";
import { keptRead } from '@/shared/ui/keptRead';
import { listPartOption } from "@/shared/ui/listPart";
import { showApiError, showDone } from "@/shared/ui/notify";
import {
  fetchRolloverRecipients,
  rolloverRecipientsKey,
  saveRolloverRecipients,
  searchUsers,
  UsersShown,
  type ProjectRolloverRecipientInput,
  type ProjectRolloverRecipientsView,
} from "./rolloverRecipientsApi";

/** A draft row: a user or a role, with channels and with what we show next to it. */
interface DraftRow {
  readonly userId: number | null;
  readonly roleId: number | null;
  readonly name: string;
  readonly email: boolean;
  readonly myTasks: boolean;
  readonly isActive: boolean;
  /** Only for a user: whether an email address exists; for a role — `null`. */
  readonly hasEmail: boolean | null;
}

export { rolloverRecipientsKey };

const keyOf = (row: Pick<DraftRow, "userId" | "roleId">): string =>
  row.userId !== null ? `u${String(row.userId)}` : `r${String(row.roleId)}`;

function draftOf(view: ProjectRolloverRecipientsView): DraftRow[] {
  return view.recipients.map((r) => ({
    userId: r.userId ?? null,
    roleId: r.roleId ?? null,
    name: r.name,
    email: r.email,
    myTasks: r.myTasks,
    isActive: r.isActive,
    hasEmail: r.hasEmail ?? null,
  }));
}

function sourceText(
  source: ProjectRolloverRecipientsView["effectiveSource"],
): string {
  return source === "Project"
    ? t("projectRollover.recipients.source.project")
    : source === "System"
      ? t("projectRollover.recipients.source.system")
      : source === "Owner"
        ? t("projectRollover.recipients.source.owner")
        : t("projectRollover.recipients.source.manageRole");
}

/**
 * ✎ project-window (stage 6, §9 items 1, 7): who receives year rollover notifications — the project list (`projectId`) or
 * system defaults (without `projectId`). A row is a user or a role, channels "Email" and "My tasks"; an empty list means
 * "as in the system" (for system ones — the project owner). Under the list — who will receive now.
 *
 * Embedded: the "Next-year project" section of project settings (`ProjectRolloverSection`, with `projectId`) and the system defaults
 * dialog of the year rollover (`ProjectRolloverDefaultsDialog`, without `projectId`).
 * ⚠ User search — `Security.ManageUsers` or `Project.Manage` (✎ 15.12; without the first the server does not return email
 * addresses and does not search by them); with neither only roles can be chosen (`/roles/approvers`). Already added users stay.
 */
export function RolloverRecipientsEditor({
  projectId,
  onDirtyChange,
}: {
  readonly projectId?: number | undefined;
  /** ✎ 15.12: whether there is an unsaved draft — for the `dirty` of the dialog the editor is embedded in. */
  readonly onDirtyChange?: ((dirty: boolean) => void) | undefined;
}): JSX.Element {
  const queryClient = useQueryClient();
  const session = useSession();
  const seesEmails = can(session.data, "Security.ManageUsers");
  const canSearchUsers = seesEmails || can(session.data, "Project.Manage");
  // Two editors may be on the page at once (project + system defaults dialog) — the heading id is unique.
  const titleId = useId();
  const key = rolloverRecipientsKey(projectId);
  const view = useQuery({
    queryKey: key,
    queryFn: () => fetchRolloverRecipients(projectId),
  });
  const roles = useQuery({
    queryKey: approverRolesKey,
    queryFn: fetchApproverRoles,
  });
  const [draft, setDraft] = useState<DraftRow[] | null>(null);
  const hasDraft = draft !== null;
  useEffect(() => {
    onDirtyChange?.(hasDraft);
  }, [hasDraft, onDirtyChange]);
  const [search, setSearch] = useState("");
  const term = search.trim();
  const users = useQuery({
    queryKey: ["users", "search", term],
    queryFn: () => searchUsers(term),
    enabled: canSearchUsers && term.length >= 2,
  });

  const save = useMutation({
    mutationFn: (rows: DraftRow[]) =>
      saveRolloverRecipients(
        projectId,
        rows.map((r): ProjectRolloverRecipientInput =>
          r.userId !== null
            ? { userId: r.userId, email: r.email, myTasks: r.myTasks }
            : { roleId: r.roleId, email: r.email, myTasks: r.myTasks },
        ),
      ),
    onSuccess: (saved) => {
      queryClient.setQueryData(key, saved);
      setDraft(null);
      showDone(t("projectRollover.recipients.saved"));
    },
    onError: showApiError,
  });

  const title = (
    <Title order={4} id={titleId}>
      {t("projectRollover.recipients.title")}
    </Title>
  );

  const { lost, notice } = keptRead(view);
  if (lost !== null) {
    return (
      <Stack gap="sm">
        {title}
        {lost}
      </Stack>
    );
  }

  if (view.data === undefined) {
    return (
      <Stack gap="sm">
        {title}
        <Skeleton height={120} radius="sm" data-rollover-recipients="pending" />
      </Stack>
    );
  }

  const rows = draft ?? draftOf(view.data);
  const dirty = draft !== null;
  const locked = save.isPending;
  const present = new Set(rows.map(keyOf));
  const update = (next: DraftRow[]): void => setDraft(next);
  const patch = (row: DraftRow, change: Partial<DraftRow>): void =>
    update(
      rows.map((r) => (keyOf(r) === keyOf(row) ? { ...r, ...change } : r)),
    );

  const addUser = (value: string | null): void => {
    const user = (users.data ?? []).find((u) => String(u.id) === value);
    setSearch("");
    if (user === undefined || present.has(`u${String(user.id)}`)) return;
    update([
      ...rows,
      {
        userId: user.id,
        roleId: null,
        name: user.displayName,
        email: true,
        myTasks: true,
        isActive: user.isActive,
        // Without `Security.ManageUsers` the server does not return addresses: whether one exists is unknown until saving (then the server will say).
        hasEmail: seesEmails ? (user.email ?? "") !== "" : null,
      },
    ]);
  };

  const addRole = (value: string | null): void => {
    const role = (roles.data ?? []).find((r) => String(r.id) === value);
    if (role === undefined || present.has(`r${String(role.id)}`)) return;
    update([
      ...rows,
      {
        userId: null,
        roleId: role.id,
        name: role.code,
        email: true,
        myTasks: true,
        isActive: true,
        hasEmail: null,
      },
    ]);
  };

  const userOptions = (users.data ?? [])
    .slice(0, UsersShown)
    .filter((u) => !present.has(`u${String(u.id)}`))
    .map((u) => ({
      value: String(u.id),
      label: u.email ? `${u.displayName} (${u.email})` : u.displayName,
    }));
  const usersPart =
    (users.data?.length ?? 0) > UsersShown
      ? { shown: userOptions.length, total: null }
      : null;
  const roleOptions = (roles.data ?? [])
    .filter((r) => !present.has(`r${String(r.id)}`))
    .map((r) => ({ value: String(r.id), label: r.code }));

  return (
    <Stack
      gap="sm"
      aria-labelledby={titleId}
      component="section"
    >
      {title}
      {notice}
      <Text size="sm" c="dimmed">
        {projectId === undefined
          ? t("projectRollover.recipients.defaultsHint")
          : t("projectRollover.recipients.hint")}
      </Text>
      {view.data.mailConfigured ? null : (
        <Alert
          color="statusWarning"
          variant="light"
          data-rollover-mail="not-configured"
        >
          {t("projectRollover.recipients.mailNotConfigured")}
        </Alert>
      )}

      {rows.length === 0 ? (
        <Text size="sm" data-rollover-recipients="empty">
          {projectId === undefined
            ? t("projectRollover.recipients.emptyDefaults")
            : t("projectRollover.recipients.empty")}
        </Text>
      ) : (
        <Table>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t("projectRollover.recipients.recipient")}</Table.Th>
              <Table.Th>
                {t("projectRollover.recipients.channelEmail")}
              </Table.Th>
              <Table.Th>
                {t("projectRollover.recipients.channelMyTasks")}
              </Table.Th>
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((row) => (
              <Table.Tr key={keyOf(row)} data-rollover-recipient={keyOf(row)}>
                <Table.Td>
                  <Group gap="xs">
                    <Badge
                      variant="light"
                      color={row.userId !== null ? "brand" : "gray"}
                    >
                      {row.userId !== null
                        ? t("projectRollover.recipients.user")
                        : t("projectRollover.recipients.role")}
                    </Badge>
                    <Text size="sm">{row.name}</Text>
                    {row.isActive ? null : (
                      <Text size="xs" c="dimmed">
                        {t("projectRollover.recipients.inactive")}
                      </Text>
                    )}
                    {row.hasEmail === false && row.email ? (
                      <Text size="xs" c="dimmed" data-rollover-no-email>
                        {t("projectRollover.recipients.noEmail")}
                      </Text>
                    ) : null}
                  </Group>
                </Table.Td>
                <Table.Td>
                  <Checkbox
                    aria-label={`${t("projectRollover.recipients.channelEmail")}: ${row.name}`}
                    checked={row.email}
                    disabled={locked}
                    onChange={(e) =>
                      patch(row, { email: e.currentTarget.checked })
                    }
                  />
                </Table.Td>
                <Table.Td>
                  <Checkbox
                    aria-label={`${t("projectRollover.recipients.channelMyTasks")}: ${row.name}`}
                    checked={row.myTasks}
                    disabled={locked}
                    onChange={(e) =>
                      patch(row, { myTasks: e.currentTarget.checked })
                    }
                  />
                </Table.Td>
                <Table.Td>
                  <CloseButton
                    aria-label={t("projectRollover.recipients.remove", {
                      name: row.name,
                    })}
                    disabled={locked}
                    onClick={() =>
                      update(rows.filter((r) => keyOf(r) !== keyOf(row)))
                    }
                  />
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}

      <Group grow align="flex-start">
        {canSearchUsers ? (
          <Select
            label={t("projectRollover.recipients.addUser")}
            placeholder={t("projectRollover.recipients.addUserPlaceholder")}
            data={[...userOptions, ...listPartOption(usersPart)]}
            searchable
            searchValue={search}
            onSearchChange={setSearch}
            value={null}
            onChange={addUser}
            filter={({ options }) => options}
            disabled={locked}
          />
        ) : (
          <Text size="sm" c="dimmed" data-rollover-users="unavailable">
            {t("projectRollover.recipients.usersUnavailable")}
          </Text>
        )}
        <Select
          label={t("projectRollover.recipients.role")}
          data={roleOptions}
          searchable
          value={null}
          onChange={addRole}
          disabled={locked || roles.isError}
        />
      </Group>

      <Group>
        <Button
          onClick={() => save.mutate(rows)}
          // F322: the server keeps no version of it, so what is shown could be written over a newer edit unseen.
          disabled={!dirty || notice !== null}
          loading={locked}
        >
          {t("projectRollover.recipients.save")}
        </Button>
      </Group>

      {projectId === undefined ? null : (
        <Stack
          gap="xs"
          data-rollover-effective={view.data.effectiveSource ?? ""}
        >
          <Text size="sm" fw={600}>
            {t("projectRollover.recipients.effective")} —{" "}
            {sourceText(view.data.effectiveSource)}
          </Text>
          {view.data.effective.length === 0 ? (
            <Text size="sm" c="dimmed">
              {t("projectRollover.recipients.effectiveNone")}
            </Text>
          ) : (
            view.data.effective.map((e) => (
              <Text size="sm" key={e.userId}>
                {e.displayName}
                {e.email && !e.hasEmail
                  ? ` — ${t("projectRollover.recipients.noEmail")}`
                  : ""}
              </Text>
            ))
          )}
        </Stack>
      )}
    </Stack>
  );
}
