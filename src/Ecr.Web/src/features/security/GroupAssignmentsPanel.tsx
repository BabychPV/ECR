import { Suspense, useState, type JSX } from 'react';
import {
  Alert,
  Button,
  Code,
  Group,
  Select,
  Skeleton,
  Stack,
  Table,
  Text,
  TextInput,
  Title,
} from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { EcrApiError, apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { RoleView } from '@/api/types';
import { formatDateOnly } from '@/shared/format';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import { Timestamp } from '@/shared/ui/Timestamp';
import { ValidityZones } from './DatedRoleNotices';
import { roleLabel } from './roleLabel';
import { useSearchSelect } from '@/shared/theme/menuDefaults';
import { t } from '@/shared/i18n';
import {
  EmptyScope,
  ScopeFields,
  ScopeGlobalWarning,
  ScopeNarrowedWarning,
  ScopeSummary,
  scopeToDto,
  isDocumentRole,
  scopeValid,
  useGrantableProjects,
  useProjectSheets,
  type ScopeEntry,
} from './roleScope';
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * The date field is behind `import()` (`D-132`), as everywhere in the product. A1-02: until then there was a static import of
 * `@mantine/dates` here, and the strict-parse field (`StrictDateInput`) became a separate shared chunk, whose
 * name settled in the preload map of every route with a date field.
 */
const DateInput = lazyPart(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateInput }));

type Assignment = components['schemas']['GroupRoleAssignmentView'];
type AssignRequest = components['schemas']['AssignGroupRoleRequest'];
type Assigned = components['schemas']['GroupRoleAssignedResult'];

const URL = '/api/v1/security/group-assignments';

/**
 * A boundary that does not exist: "valid without end" / "from always".
 *
 * ⛔ Not a dash: in this application a dash means "there is no value", and here a value
 * exists - unboundedness. The same is done in `RegistriesPage` and the methodology constants.
 */
const Unbounded = '…';

/** Dangerous permissions from a `409` refusal; `null` - a refusal about something else. */
export function dangerousPermissions(error: unknown): string[] | null {
  if (!(error instanceof EcrApiError)) return null;

  const list = error.problem.extensions2?.['dangerousPermissions'];
  return Array.isArray(list) ? list.map(String) : null;
}

/**
 * Roles assigned to catalog groups: list, revocation, assignment.
 *
 * ⚠ A minimal consumer of the endpoints; the full "Groups" tab is separate.
 */
export function GroupAssignmentsPanel({ roles }: { roles: RoleView[] }): JSX.Element {
  const queryClient = useQueryClient();
  const [roleId, setRoleId] = useState<string | null>(null);
  const roleOptions = roles.map((role) => ({ value: String(role.id), label: roleLabel(role) }));
  const roleSearch = useSearchSelect(roleOptions, roleId);
  const [principal, setPrincipal] = useState('');
  const [validFrom, setValidFrom] = useState<Date | null>(null);
  const [validTo, setValidTo] = useState<Date | null>(null);

  // FR-6.14: scope; empty projects - all projects (the `scope` field is not
  // sent). D-214: sheets and periods narrow the role inside projects.
  // ⚠ The scope of an existing assignment can be changed only by "revoke and
  // assign again" - the same on the server, there is no separate editing.
  const [scope, setScope] = useState<ScopeEntry>(EmptyScope);
  const { projects } = useGrantableProjects(true);
  const { sheets } = useProjectSheets(true);
  const scopeDto = scopeToDto(scope);

  // ⛔ R-06/X-01: revoking a role from groups went with one press - and that is
  // the rights of ALL members of the catalog group at once.
  const [revoking, setRevoking] = useState<Assignment | null>(null);

  // A calendar date for the server (`DateOnly`) - the day that was chosen (L9-17: `shared/format/dateOnly`).
  const from = formatDateOnly(validFrom);
  const to = formatDateOnly(validTo);
  // `YYYY-MM-DD` is compared as a string; equal dates are allowed - `validTo` is inclusive.
  const orderBroken = from !== null && to !== null && to < from;

  const list = useQuery({ queryKey: ['group-assignments'], queryFn: () => apiFetch<Assignment[]>(URL) });
  const refresh = (): Promise<void> => queryClient.invalidateQueries({ queryKey: ['group-assignments'] });

  // ⚠ `handled`: the "role is dangerous" refusal is shown by the form itself - with the list of
  // permissions and a confirmation button; the other refusals go as an ordinary notification.
  const assign = useMutation<Assigned, Error, boolean>({
    meta: { handled: true },
    mutationFn: (confirmDangerous) =>
      apiFetch<Assigned>(URL, {
        method: 'POST',
        body: JSON.stringify({
          roleId: Number(roleId),
          principal: principal.trim(),
          confirmDangerous,
          // An unset boundary is not sent at all: for the server it is the same as `null`.
          ...(from !== null && { validFrom: from }),
          ...(to !== null && { validTo: to }),
          ...(scopeDto !== null && { scope: scopeDto }),
        } satisfies AssignRequest),
      }),
    onSuccess: async (result) => {
      await refresh();
      setPrincipal('');
      setValidFrom(null);
      setValidTo(null);
      setScope(EmptyScope);
      showDone(t(result.effectiveAfterNextSignIn ? 'groupRoles.assignedNextSignIn' : 'groupRoles.assigned'));
    },
    onError: (error) => {
      if (dangerousPermissions(error) === null) showApiError(error);
    },
  });

  const revoke = useMutation({
    // ⚠ The path as a literal: the `EndpointCoverageTests` guard looks for the consumer by text.
    mutationFn: (id: number) =>
      apiFetch<void>(`/api/v1/security/group-assignments/${id}`, { method: 'DELETE' }),
    onSuccess: async () => {
      await refresh();
      setRevoking(null);
      showDone(t('groupRoles.revoked'));
    },
    onError: showApiError,
  });

  const dangerous = dangerousPermissions(assign.error);

  return (
    <Stack gap="xs" mb="lg">
      <Title order={5}>{t('groupRoles.title')}</Title>

      {/* ⛔ A list failure is NOT "no groups have anything assigned": an empty table
          under the header read exactly that way. The form below stays - it does not
          depend on the list. */}
      <ErrorAlert error={list.error} onRetry={() => void list.refetch()} />

      {/* ⛔ X-14: until then a list in flight and an empty list looked the same -
          a bare table header without a single row. */}
      {list.error === null && list.isPending && (
        <Skeleton height={80} radius="sm" data-group-assignments="pending" />
      )}

      {list.error === null && !list.isPending && list.data.length === 0 && (
        <Text size="sm" c="dimmed" data-group-assignments="empty">
          {t('groupRoles.empty')}
        </Text>
      )}

      {list.error === null && !list.isPending && list.data.length > 0 && (
      <Table striped>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('groupRoles.group')}</Table.Th>
            <Table.Th>{t('security.role')}</Table.Th>
            <Table.Th>{t('groupRoles.validFrom')}</Table.Th>
            <Table.Th>{t('groupRoles.validTo')}</Table.Th>
            <Table.Th>{t('groupRoles.scope')}</Table.Th>
            <Table.Th />
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {list.data.map((row) => (
            <Table.Tr key={row.id}>
              <Table.Td>
                {row.principalName !== null && <Text size="sm">{row.principalName}</Text>}
                <Code>{row.principalSid}</Code>
              </Table.Td>
              <Table.Td>{row.roleCode}</Table.Td>
              <Table.Td>
                <Timestamp value={row.validFrom} dateOnly fallback={Unbounded} />
              </Table.Td>
              <Table.Td>
                <Timestamp value={row.validTo} dateOnly fallback={Unbounded} />
                {(row.validFrom !== null || row.validTo !== null) && <ValidityZones zones={row.validityZones} />}
              </Table.Td>
              <Table.Td data-column="scope">
                <ScopeSummary
                  projectIds={row.scope?.projects}
                  projects={projects}
                  sheets={row.scope?.sheets}
                  periods={row.scope?.periods}
                />
              </Table.Td>
              <Table.Td>
                <Button
                  size="xs"
                  variant="subtle"
                  color="statusError"
                  loading={revoke.isPending && revoke.variables === row.id}
                  onClick={() => setRevoking(row)}
                >
                  {t('groupRoles.revoke')}
                </Button>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      )}

      <Text size="xs" c="dimmed">
        {t('security.roleDatesZoneHint')}
      </Text>
      {/* ✎ C-04 (tester 06.12): "Role/Valid from/Valid to lower than Group name". Hints and field errors are under the field
          (`dialogDefaults.ts`), so the row is aligned by the TOP: labels and borders on one line, and the button is a separate row
          under the fields, not pressed to the bottom of the tallest of them. */}
      <Group align="flex-start" gap="xs">
        <Select
          label={t('security.role')}
          // C-07: the role name in the interface language, not the code (`roleLabel` - the same as in the role list); the list is on
          // the client, so "filter + Enter" takes the only match, Esc returns the search to the chosen role (`useSearchSelect`).
          data={roleOptions}
          value={roleId}
          onChange={setRoleId}
          {...roleSearch}
        />
        <TextInput
          label={t('groupRoles.principal')}
          description={t('groupRoles.principalHint')}
          value={principal}
          onChange={(event) => setPrincipal(event.currentTarget.value)}
        />
        {/* The display format `YYYY-MM-DD` is set by `StrictDateInput` - unambiguous and independent of the browser locale. */}
        <Suspense fallback={<Skeleton height={60} />}>
          <DateInput
            label={t('groupRoles.validFrom')}
            placeholder={Unbounded}
            clearable
            value={validFrom}
            onChange={setValidFrom}
          />
          <DateInput
            label={t('groupRoles.validTo')}
            placeholder={Unbounded}
            clearable
            value={validTo}
            onChange={setValidTo}
            error={orderBroken ? t('groupRoles.validityOrder') : undefined}
          />
        </Suspense>
        <ScopeFields
          value={scope}
          onChange={setScope}
          projects={projects}
          sheets={sheets}
          hint={t('groupRoles.scopeChangeHint')}
          documentRole={isDocumentRole(roles.find((r) => String(r.id) === roleId))}
        />
      </Group>
      <Group gap="xs">
        <Button
          disabled={
            roleId === null ||
            principal.trim().length === 0 ||
            orderBroken ||
            !scopeValid(scope) ||
            (assign.isPending && assign.variables === true)
          }
          // ⚠ Only its own action: "Assign anyway" below is the same mutation with a different
          // argument, and exactly the button that was pressed must spin.
          loading={assign.isPending && assign.variables === false}
          onClick={() => assign.mutate(false)}
        >
          {t('groupRoles.assign')}
        </Button>
      </Group>

      {scopeDto !== null && <ScopeGlobalWarning />}
      {scopeDto !== null && (scopeDto.sheets !== undefined || scopeDto.periods !== undefined) && (
        <ScopeNarrowedWarning />
      )}

      {dangerous !== null && (
        <Alert color="statusError" title={t('groupRoles.dangerousTitle')}>
          <Text size="sm">{dangerous.join(', ')}</Text>
          <Button
            mt="xs"
            color="statusError"
            // ⛔ X-14: without `loading` a second press while the first was in flight gave
            // TWO assignments of a dangerous role.
            loading={assign.isPending && assign.variables === true}
            onClick={() => assign.mutate(true)}
          >
            {t('groupRoles.assignAnyway')}
          </Button>
        </Alert>
      )}

      <ConfirmModal
        opened={revoking !== null}
        title={t('groupRoles.revokeTitle', {
          role: revoking?.roleCode ?? '',
          group: revoking?.principalName ?? revoking?.principalSid ?? '',
        })}
        text={t('groupRoles.revokeText')}
        verb={t('groupRoles.revoke')}
        isPending={revoke.isPending}
        onConfirm={() => {
          if (revoking !== null) revoke.mutate(revoking.id);
        }}
        onClose={() => setRevoking(null)}
      />
    </Stack>
  );
}
