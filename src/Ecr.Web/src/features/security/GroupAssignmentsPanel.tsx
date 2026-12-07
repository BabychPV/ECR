import { lazy, Suspense, useState, type JSX } from 'react';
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

/**
 * Поле дати — за `import()` (`D-132`), як скрізь у продукті. A1-02: доти тут був статичний імпорт
 * `@mantine/dates`, і поле строгого розбору (`StrictDateInput`) ставало окремим спільним чанком, чиє
 * ім'я осідало в карті передзавантаження кожного маршруту з полем дати.
 */
const DateInput = lazy(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateInput }));

type Assignment = components['schemas']['GroupRoleAssignmentView'];
type AssignRequest = components['schemas']['AssignGroupRoleRequest'];
type Assigned = components['schemas']['GroupRoleAssignedResult'];

const URL = '/api/v1/security/group-assignments';

/**
 * Межа, якої немає: «діє без кінця» / «від завжди».
 *
 * ⛔ Не тире: тире в цьому застосунку означає «значення немає», а тут значення
 * є — необмеженість. Так само зроблено в `RegistriesPage` і константах методик.
 */
const Unbounded = '…';

/** Небезпечні права з відмови `409`; `null` — відмова про інше. */
export function dangerousPermissions(error: unknown): string[] | null {
  if (!(error instanceof EcrApiError)) return null;

  const list = error.problem.extensions2?.['dangerousPermissions'];
  return Array.isArray(list) ? list.map(String) : null;
}

/**
 * Ролі, призначені групам каталогу: перелік, відкликання, призначення.
 *
 * ⚠ Мінімальний споживач ендпоінтів; повноцінна вкладка «Групи» — окремо.
 */
export function GroupAssignmentsPanel({ roles }: { roles: RoleView[] }): JSX.Element {
  const queryClient = useQueryClient();
  const [roleId, setRoleId] = useState<string | null>(null);
  const roleOptions = roles.map((role) => ({ value: String(role.id), label: roleLabel(role) }));
  const roleSearch = useSearchSelect(roleOptions, roleId);
  const [principal, setPrincipal] = useState('');
  const [validFrom, setValidFrom] = useState<Date | null>(null);
  const [validTo, setValidTo] = useState<Date | null>(null);

  // ФВ-6.14: область дії; порожні проєкти — усі проєкти (поле `scope` не
  // шлеться). D-214: аркуші й періоди звужують роль усередині проєктів.
  // ⚠ Змінити область наявного призначення можна лише «відкликати й
  // призначити знову» — так і на сервері, окремого редагування немає.
  const [scope, setScope] = useState<ScopeEntry>(EmptyScope);
  const { projects } = useGrantableProjects(true);
  const { sheets } = useProjectSheets(true);
  const scopeDto = scopeToDto(scope);

  // ⛔ R-06/X-01: відкликання ролі в групи йшло одним натисканням — а це
  // права ВСІХ членів групи каталогу одразу.
  const [revoking, setRevoking] = useState<Assignment | null>(null);

  // Календарна дата для сервера (`DateOnly`) — та доба, яку обрано (L9-17: `shared/format/dateOnly`).
  const from = formatDateOnly(validFrom);
  const to = formatDateOnly(validTo);
  // `YYYY-MM-DD` порівнюється як рядок; рівні дати дозволені — `validTo` включно.
  const orderBroken = from !== null && to !== null && to < from;

  const list = useQuery({ queryKey: ['group-assignments'], queryFn: () => apiFetch<Assignment[]>(URL) });
  const refresh = (): Promise<void> => queryClient.invalidateQueries({ queryKey: ['group-assignments'] });

  // ⚠ `handled`: відмову «роль небезпечна» показує сама форма — з переліком
  // прав і кнопкою підтвердження; решта відмов іде звичайним сповіщенням.
  const assign = useMutation<Assigned, Error, boolean>({
    meta: { handled: true },
    mutationFn: (confirmDangerous) =>
      apiFetch<Assigned>(URL, {
        method: 'POST',
        body: JSON.stringify({
          roleId: Number(roleId),
          principal: principal.trim(),
          confirmDangerous,
          // Незадана межа не шлеться взагалі: для сервера це те саме, що `null`.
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
    // ⚠ Шлях літералом: сторож `EndpointCoverageTests` шукає споживача за текстом.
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

      {/* ⛔ Відмова переліку — НЕ «групам нічого не призначено»: порожня таблиця
          під заголовком читалася саме так. Форма нижче лишається — вона від
          переліку не залежить. */}
      <ErrorAlert error={list.error} onRetry={() => void list.refetch()} />

      {/* ⛔ X-14: доти перелік у дорозі й порожній перелік виглядали однаково —
          голий заголовок таблиці без жодного рядка. */}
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
      {/* ✎ C-04 (тестер 06.12): «Role/Valid from/Valid to нижче за Group name». Підказки й помилки полів — під полем
          (`dialogDefaults.ts`), тож ряд вирівняний за ВЕРХОМ: підписи й рамки на одній лінії, а кнопка — окремим рядком
          під полями, а не притиснута до низу найвищого з них. */}
      <Group align="flex-start" gap="xs">
        <Select
          label={t('security.role')}
          // C-07: назва ролі мовою інтерфейсу, а не код (`roleLabel` — та сама, що в переліку ролей); перелік — на
          // клієнті, тож «фільтр + Enter» бере єдиний збіг, Esc повертає пошук до обраної ролі (`useSearchSelect`).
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
        {/* Формат показу `YYYY-MM-DD` задає `StrictDateInput` — однозначний і не залежить від локалі браузера. */}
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
          // ⚠ Лише своя дія: «Assign anyway» нижче — та сама мутація з іншим
          // аргументом, і крутитися має саме та кнопка, яку натиснули.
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
            // ⛔ X-14: без `loading` друге натискання поки летить перше давало
            // ДВА призначення небезпечної ролі.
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
