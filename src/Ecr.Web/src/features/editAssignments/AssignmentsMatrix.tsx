import type { JSX } from 'react';
import { ActionIcon, Button, Group, Menu, Stack, Table, Text, VisuallyHidden } from '@mantine/core';
import { formatMonthName } from '@/shared/format';
import { t } from '@/shared/i18n';
import { AssignmentBadge } from './AssignmentBadge';
import { compareAssignments, isHandoff, levelLabel, levelOf, nextMonthSlice, sliceLabel } from './model';
import type { EditAssignment, RecipientStatus } from './types';

export type MatrixView = 'months' | 'people';

export interface MatrixActions {
  readonly onValidate: (assignment: EditAssignment) => void;
  readonly onReturn: (assignment: EditAssignment) => void;
  /** Видача передач (редагувати, повторити, зняти) — немає в того, хто лише погоджує (P-1129-ACCESS). */
  readonly onEdit?: (assignment: EditAssignment) => void;
  readonly onRepeat?: (assignment: EditAssignment) => void;
  readonly onRemove?: (assignment: EditAssignment) => void;
  /** ✎ access-gaps AC-19: переприв'язати передачу вимкненого видавця (лише той, хто видає передачі). */
  readonly onReassignIssuer?: (assignment: EditAssignment) => void;
}

const Months = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12] as const;

/** Матриця «місяць × виконавець × статус»: подання «Months» — рядок = передача. */
function MonthsTable({
  assignments,
  actions,
  me,
}: {
  readonly assignments: readonly EditAssignment[];
  readonly actions: MatrixActions | undefined;
  readonly me: number | null;
}): JSX.Element {
  return (
    <Table.ScrollContainer minWidth={320}>
      <Table data-testid="edit-assignments-months">
        <Table.Thead>
          <Table.Tr>
            <Table.Th scope="col">{t('editAssign.col.slice')}</Table.Th>
            <Table.Th scope="col">{t('editAssign.col.executors')}</Table.Th>
            <Table.Th scope="col">{t('editAssign.col.status')}</Table.Th>
            <Table.Th scope="col">
              <VisuallyHidden>{t('editAssign.col.actions')}</VisuallyHidden>
            </Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {[...assignments].sort(compareAssignments).map((a) => (
            <Table.Tr key={a.id} data-assignment-id={a.id}>
              <Table.Th scope="row" fw={500}>
                {sliceLabel(a.slice)}
              </Table.Th>
              <Table.Td>
                <Stack gap="xs">
                  {a.recipients.length === 0 ? (
                    <Text size="sm" c="dimmed">
                      {t('editAssign.ownerOnly')}
                    </Text>
                  ) : (
                    a.recipients.map((r) => (
                      <Group key={r.userId} gap="xs" wrap="nowrap">
                        <Text size="sm">{r.displayName}</Text>
                        {r.isActive ? null : (
                          <Text size="xs" c="dimmed">
                            {t('editAssign.inactive')}
                          </Text>
                        )}
                        {r.visibility === 'NotVisible' ? (
                          // RC20 D-2: виконавець не бачить документ чи аркуш - передача для нього без ефекту.
                          <Text size="xs" c="dimmed" data-testid="recipient-not-visible" title={t('editAssign.notVisibleHint')}>
                            {t('editAssign.notVisible')}
                            <VisuallyHidden>{t('editAssign.notVisibleHint')}</VisuallyHidden>
                          </Text>
                        ) : null}
                        <AssignmentBadge state={r.status} />
                      </Group>
                    ))
                  )}
                </Stack>
                {a.recipients.some((r) => r.status === 'Returned' && r.returnReason) ? (
                  <Text size="xs" c="dimmed" mt="xs">
                    {t('editAssign.returnedWith', {
                      reason: a.recipients.find((r) => r.status === 'Returned' && r.returnReason)?.returnReason ?? '',
                    })}
                  </Text>
                ) : null}
              </Table.Td>
              <Table.Td>
                <AssignmentBadge state={a.status} />
                {/* D-443: рівень учасника — словом (не лише кольором); поза заголовком рядка, щоб ім'я рядка лишалось областю. */}
                <Text size="xs" c="dimmed" mt="xs" data-testid="assignment-level" data-level={levelOf(a)}>
                  {t('editAssign.levelLabel', { level: levelLabel(levelOf(a)) })}
                </Text>
                <IssuerInactive assignment={a} onReassign={actions?.onReassignIssuer} />
              </Table.Td>
              <Table.Td>{actions === undefined ? null : <RowMenu assignment={a} actions={actions} me={me} />}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Table.ScrollContainer>
  );
}

/**
 * ✎ access-gaps AC-19: видавець вимкнений — за R7 передача не діє (виконавець не бачить і не пише). Не ховаємо: позначка
 * словом і кнопка переприв'язки для того, хто видає передачі.
 */
function IssuerInactive({
  assignment,
  onReassign,
}: {
  readonly assignment: EditAssignment;
  readonly onReassign: ((assignment: EditAssignment) => void) | undefined;
}): JSX.Element | null {
  if (assignment.issuerActive !== false) return null;
  return (
    <Stack gap="xs" mt="xs" data-testid="assignment-issuer-inactive">
      <Text size="xs" c="statusError" title={t('editAssign.issuerInactiveHint', { issuer: assignment.delegatedByDisplayName })}>
        {t('editAssign.issuerInactive', { issuer: assignment.delegatedByDisplayName })}
      </Text>
      {onReassign === undefined ? null : (
        <Button size="compact-xs" variant="light" onClick={() => onReassign(assignment)}>
          {t('editAssign.reassignIssuer')}
        </Button>
      )}
    </Stack>
  );
}

function RowMenu({
  assignment,
  actions,
  me,
}: {
  readonly assignment: EditAssignment;
  readonly actions: MatrixActions;
  readonly me: number | null;
}): JSX.Element | null {
  const label = sliceLabel(assignment.slice);
  // ✎ P-1129-ACCESS: виконавець власну роботу не погоджує (сервер 403). У Legacy менеджер-виконавець міг: погоджувач, що
  // ще й видає передачі (`onEdit`), лишається як був — відмову режиму власника дає сервер.
  const ownWork = actions.onEdit === undefined && assignment.recipients.some((r) => r.userId === me);
  // D-443: цикл «Заповнено → Валідовано/Повернуто», «наступний місяць» і майстер — лише для передачі місяця (Write).
  const handoff = isHandoff(assignment);
  const canRepeat = handoff && nextMonthSlice(assignment.slice) !== null;
  const reviewable = handoff && !ownWork && (assignment.status === 'Filled' || assignment.status === 'Validated');
  const { onEdit, onRepeat, onRemove } = actions;
  if (!reviewable && onEdit === undefined && onRepeat === undefined && onRemove === undefined) return null;

  return (
    <Menu position="bottom-end" withinPortal>
      <Menu.Target>
        <ActionIcon variant="subtle" color="gray" aria-label={t('editAssign.rowActions', { slice: label })}>
          <span aria-hidden="true">⋯</span>
        </ActionIcon>
      </Menu.Target>
      <Menu.Dropdown>
        {reviewable && assignment.status === 'Filled' ? (
          <Menu.Item onClick={() => actions.onValidate(assignment)}>{t('editAssign.validate')}</Menu.Item>
        ) : null}
        {reviewable ? <Menu.Item onClick={() => actions.onReturn(assignment)}>{t('editAssign.return')}</Menu.Item> : null}
        {handoff && onEdit !== undefined ? <Menu.Item onClick={() => onEdit(assignment)}>{t('editAssign.edit')}</Menu.Item> : null}
        {canRepeat && onRepeat !== undefined ? (
          <Menu.Item onClick={() => onRepeat(assignment)}>{t('editAssign.repeatNext')}</Menu.Item>
        ) : null}
        {onRemove !== undefined ? (
          <Menu.Item color="statusError" onClick={() => onRemove(assignment)}>
            {t('editAssign.remove')}
          </Menu.Item>
        ) : null}
      </Menu.Dropdown>
    </Menu>
  );
}

/** Сервер віддає статус рядком; невідомий малюється нейтрально («передано»). */
function recipientStatus(status: string): RecipientStatus {
  return status === 'Filled' || status === 'Returned' ? status : 'Assigned';
}

/** Коротка позначка статусу виконавця в клітинці «людина × місяць»; повне слово — для читалки. */
function CellMark({ status }: { readonly status: RecipientStatus }): JSX.Element {
  const glyph = status === 'Filled' ? '●' : status === 'Returned' ? '↩' : '◔';
  const word =
    status === 'Filled' ? t('editAssign.status.Filled') : status === 'Returned' ? t('editAssign.status.Returned') : t('editAssign.status.Assigned');

  return (
    <span title={word}>
      <span aria-hidden="true">{glyph}</span>
      <VisuallyHidden>{word}</VisuallyHidden>
    </span>
  );
}

/** Подання «People»: виконавець × місяці (січень…грудень), реальна таблиця із `scope`. */
function PeopleTable({ assignments }: { readonly assignments: readonly EditAssignment[] }): JSX.Element {
  const people = new Map<number, string>();
  for (const a of assignments) for (const r of a.recipients) people.set(r.userId, r.displayName);

  const cell = (userId: number, month: number): RecipientStatus | null => {
    const match = assignments.find((a) => a.slice.monthNumber === month && a.recipients.some((r) => r.userId === userId));

    const status = match?.recipients.find((r) => r.userId === userId)?.status;

    return status === undefined ? null : recipientStatus(status);
  };

  return (
    <Table.ScrollContainer minWidth={420}>
      <Table data-testid="edit-assignments-people">
        <Table.Thead>
          <Table.Tr>
            <Table.Th scope="col">{t('editAssign.col.person')}</Table.Th>
            {Months.map((m) => (
              <Table.Th key={m} scope="col" title={formatMonthName(m)}>
                {formatMonthName(m).slice(0, 3)}
              </Table.Th>
            ))}
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {[...people.entries()].map(([userId, name]) => (
            <Table.Tr key={userId}>
              <Table.Th scope="row" fw={500}>
                {name}
              </Table.Th>
              {Months.map((m) => {
                const status = cell(userId, m);

                return <Table.Td key={m}>{status === null ? null : <CellMark status={status} />}</Table.Td>;
              })}
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Table.ScrollContainer>
  );
}

export function AssignmentsMatrix({
  view,
  assignments,
  actions,
  me = null,
}: {
  readonly view: MatrixView;
  readonly assignments: readonly EditAssignment[];
  /** `undefined` - лише перегляд (не керуючий, симуляція): стовпець дій порожній. */
  readonly actions: MatrixActions | undefined;
  /** Поточний користувач: власну роботу не погоджують (P-1129-ACCESS). */
  readonly me?: number | null;
}): JSX.Element {
  return view === 'months' ? <MonthsTable assignments={assignments} actions={actions} me={me} /> : <PeopleTable assignments={assignments} />;
}
