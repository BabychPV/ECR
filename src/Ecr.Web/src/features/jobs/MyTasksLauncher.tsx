import { lazy, Suspense, useRef, useState, type JSX } from 'react';
import { Badge, Button, Group, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useMyTasks } from './useMyTasks';
import { activeJobCount } from './myTasks';
import { useMyEditAssignments } from '@/features/editAssignments/api';
import { pendingEditAssignmentCount } from '@/features/editAssignments/model';
import { useApprovalQueue } from './useApprovalQueue';
import { useReturnedSheets } from './useReturnedSheets';
import { useProjectTasks } from './useProjectTasks';

/**
 * Вхід у шухляду «My tasks» із шапки застосунку (`UI-07`, `UX-09`).
 *
 * ⛔ Права тут НЕ перевіряються, і це не недогляд. Директива №15, бекенд,
 * §BE-08: «шухляда «My tasks» у шапці (усі ролі)». Показувати чужі задачі
 * кнопка не може за побудовою: запит іде з `mine=true`, і власника бере сервер
 * із сеансу (`JobsController.List`), а не клієнт із параметра. Умова виду
 * `can(me, 'System.ViewHealth')` сховала б від більшості користувачів рівно
 * той перелік, який `Q-156` навмисно звільнив від цього права, — тобто
 * повернула б `W-09`: «закрив вкладку — готовий файл недосяжний».
 *
 * ⛔ Сама шухляда — ЛИШЕ динамічним `import()`. Оболонка потрапляє в бюджет
 * кожного маршруту (`D-132`), тож у статичному бандлі лишається тільки цей
 * файл: кнопка, позначка й запит переліку. Статичний імпорт `MyTasksDrawer`
 * тут — дефект, і його ловить `__tests__/MyTasksLauncher.test.tsx`.
 */
const loadDrawer = () => import('./MyTasksDrawer');

const MyTasksDrawer = lazy(async () => ({
  default: (await loadDrawer()).MyTasksDrawer,
}));

/** Прогрів чанка за наміром (наведення/фокус); відмова — не привід падати. */

// Блок «Потребують перерахунку» - окремий чанк: його запити й код потрібні лише відкритій шухляді.
const StaleDocumentsSection = lazy(async () => ({
  default: (await import('./StaleDocumentsSection')).StaleDocumentsSection,
}));

// Передані місяці (EA-5c) - так само окремий чанк.
const ApprovalQueueSection = lazy(async () => ({
  default: (await import('./ApprovalQueueSection')).ApprovalQueueSection,
}));

// ✎ D-449: «Повернуто на доопрацювання» - окремий чанк, як і сусідні блоки.
const ReturnedSheetsSection = lazy(async () => ({
  default: (await import('./ReturnedSheetsSection')).ReturnedSheetsSection,
}));

// ✎ project-window (етап 6, §9 п.5): «Завдання проєктів» - окремий чанк, як і сусідні блоки.
const ProjectTasksSection = lazy(async () => ({
  default: (await import('./ProjectTasksSection')).ProjectTasksSection,
}));

// ✎ AC-22: дозволи, що закінчуються, - окремий чанк (модель переліку дозволів потрібна лише відкритій шухляді).
const ExpiringPermitsSection = lazy(async () => ({
  default: (await import('./ExpiringPermitsSection')).ExpiringPermitsSection,
}));

const EditAssignmentsSection = lazy(async () => ({
  default: (await import('./EditAssignmentsSection')).EditAssignmentsSection,
}));

// ✎ TC: @згадки в чатах таблиць - так само окремий чанк, запит іде лише при відкритій шухляді.
const MentionTasksSection = lazy(async () => ({
  default: (await import('@/features/tableChat/MentionTasksSection')).MentionTasksSection,
}));

function prefetchDrawer(): void {
  loadDrawer().catch(() => undefined);
}

export function MyTasksLauncher(): JSX.Element {
  /*
   * ⛔ `L2`: шухляда закрита за замовчуванням — початкове значення `false`, і
   * жодного шляху, яким вона відкрилася б сама. Стан локальний, не в адресі:
   * пояснення — у шапці `MyTasksDrawer.tsx` (спільний `?panel=` закривав би
   * шухляду сторінки під нею).
   */
  const [opened, setOpened] = useState(false);

  // Шухляда монтується з першим відкриттям і далі лишається (анімація закриття).
  const [requested, setRequested] = useState(false);

  // RC15-E: шухляда монтується вже відкритою (лінивий чанк), і `returnFocus` Mantine не бачить переходу
  // «закрито → відкрито» - опенера не запам'ятовує, фокус після Esc падав на body (WCAG 2.4.3). Повертаємо самі.
  const opener = useRef<HTMLButtonElement | null>(null);

  const tasks = useMyTasks();
  const active = activeJobCount(tasks.data);

  // Передачі - ОКРЕМИЙ індикатор: позначка «активні фонові задачі» не міняє сенсу (DESIGN-OWNER-EDIT-GRANTS §7, M0).
  const edit = useMyEditAssignments(opened);
  const pendingEdits = pendingEditAssignmentCount(edit.data);

  /*
   * ✎ D-449 (рішення людини 24.10: «My tasks» - те, чого чекають від МЕНЕ зараз): «До погодження» й «Повернуто на
   * доопрацювання» входять у ту саму позначку «чекають на вас», що й передані місяці, - одним числом.
   * ⚠ Дешево: ті самі запити й ключі, що в блоках шухляди (перша сторінка, `limit=50`), без довантаження решти -
   * понад сторінку показується «50+». Хуки - легкі модулі без UI: чанк шухляди лічильник не тягне (бюджет D-132).
   * Після дій робочого процесу ключі скидає `SheetActions` (`refresh`).
   */
  const approvals = useApprovalQueue(opened);
  const returned = useReturnedSheets(opened);
  // ✎ project-window (етап 6): завдання проєктів - той самий доданок «чекають на вас».
  const projectTasks = useProjectTasks(opened);
  const waiting =
    pendingEdits + loadedItemCount(approvals.data) + loadedItemCount(returned.data) + loadedItemCount(projectTasks.data);
  const waitingMore = approvals.hasNextPage || returned.hasNextPage || projectTasks.hasNextPage;
  const waitingText = `${String(waiting)}${waitingMore ? '+' : ''}`;

  const label = t('jobs.myTasks');

  return (
    <>
      <Button
        ref={opener}
        variant="default"
        aria-label={label}
        aria-haspopup="dialog"
        onClick={() => {
          setRequested(true);
          setOpened(true);
        }}
        onMouseEnter={prefetchDrawer}
        onFocus={prefetchDrawer}
        leftSection={<TasksIcon />}
        rightSection={
          /*
           * ⚠ Позначка має ВЛАСНУ доступну назву, а не саме лише число:
           * читалка інакше оголосила б кнопку як «My tasks 2», і «2» нічого не
           * означало б. Число лишається видимим — це і є індикатор із `UX-09`.
           *
           * ⛔ Нуль не малюється зовсім. Позначка «0» — це шум, що змушує
           * щоразу її читати, аби пересвідчитись: нічого не відбувається.
           */
          active > 0 || waiting > 0 ? (
            <Group gap="xs" wrap="nowrap">
              {active > 0 && (
                <Badge
                  size="sm"
                  circle
                  color="brand"
                  aria-label={t('jobs.myTasksActive', { n: active })}
                  data-my-tasks-active={String(active)}
                >
                  {active}
                </Badge>
              )}
              {waiting > 0 && (
                <Badge
                  size="sm"
                  circle={!waitingMore}
                  variant="outline"
                  color="brand"
                  aria-label={t('myTasks.waitingBadge', { n: waitingText })}
                  data-my-tasks-waiting={waitingText}
                >
                  {waitingText}
                </Badge>
              )}
            </Group>
          ) : null
        }
      >
        <Text span size="xs" visibleFrom="sm">
          {label}
        </Text>
      </Button>

      {requested && (
        <Suspense fallback={null}>
          <MyTasksDrawer
            opened={opened}
            onClose={() => setOpened(false)}
            // Після завершення анімації закриття (фокус-пастка вже знята): детерміновано, без таймера.
            onExited={() => opener.current?.focus()}
            jobs={tasks.data}
            isPending={tasks.isPending}
            error={tasks.error}
            onRetry={() => void tasks.refetch()}
            staleSection={
              <>
                {/* ✎ D-449: повернута робота - найтерміновіше для автора, тому першою. */}
                <Suspense fallback={null}>
                  <ReturnedSheetsSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <MentionTasksSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <ApprovalQueueSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <EditAssignmentsSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <ProjectTasksSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <StaleDocumentsSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <ExpiringPermitsSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
              </>
            }
          />
        </Suspense>
      )}
    </>
  );
}

/**
 * ✎ D-449: скільки рядків уже завантажено сторінками переліку «чекає на мене».
 * ⚠ Кнопка - у шапці КОЖНОГО маршруту: зіпсована відповідь (не об'єкт сторінки) не має валити шапку, тож сторінка
 * без масиву `items` рахується як нуль, а не кидає в рендері.
 */
function loadedItemCount(data: { readonly pages: readonly unknown[] } | undefined): number {
  let count = 0;
  for (const page of data?.pages ?? []) {
    const items = (page as { readonly items?: unknown } | null)?.items;
    if (Array.isArray(items)) count += items.length;
  }
  return count;
}

/** Перелік із галочкою — той самий лінійний стиль, що в `shared/ui/navIcons.tsx`. */
function TasksIcon(): JSX.Element {
  return (
    <svg
      width={16}
      height={16}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d="M4 7h11" />
      <path d="M4 12h8" />
      <path d="M4 17h6" />
      <path d="m16 15 2 2 4-4" />
    </svg>
  );
}
