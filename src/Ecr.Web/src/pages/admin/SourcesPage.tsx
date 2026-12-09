import type { JSX } from 'react';
import { Anchor, Badge, Box, Button, Group, Stack, Text, Title } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useNavigate } from 'react-router-dom';
import { useMutation, useQuery } from '@tanstack/react-query';
import { apiEnqueue, apiFetch } from '@/api/client';
import { notificationCloseButtonProps, showApiError, showDone } from '@/shared/ui/notify';
import { CollectionRunsPanel } from '@/features/integration/CollectionRunsPanel';
import { CoverageEventsPanel } from '@/features/integration/CoverageEventsPanel';
import { DataSourcesTable } from '@/features/integration/DataSourcesTable';
import { listDataSources } from '@/features/integration/dataSourceApi';
import { DataSourcesQueryKey } from '@/features/integration/dataSourcesKey';
import type { CollectRequest, SourceEntityStatus } from '@/api/types';
import { can, useSession } from '@/shared/session/useSession';
import { DataTable } from '@/shared/ui/DataTable';
import { ListPage } from '@/shared/ui/ListPage';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';
import { sourceEntityLabel } from '@/features/integration/sourceEntityKind';
import { humanizeJobId } from '@/features/workflow/jobLabel';

// ✎ Людський вигляд `jobId` для тосту збору — статично: лінивий варіант (~0.8 КБ виграшу) тримав спінер «Collect»
// до підвантаження чанка, тобто змінював поведінку. Маршрут і так під ціллю (≈237.4 КБ при межі 250, `D-132`).

/**
 * Конфігуратор джерел і ручний запуск збору.
 *
 * ⛔ Запису в зовнішнє джерело тут немає і не буде: PI AF — **виключно
 * джерело** (D-44).
 *
 * ⚠ Колонка «прогалина» важливіша за колонку «останній прогін». Ознака
 * здоров'я інтеграції — журнал покриття, а не тиша: джерело, яке щоночі
 * успішно віддає нуль точок, і джерело, яке віддає дані, ззовні виглядають
 * однаково (ІНТ-3.3).
 */
export function SourcesPage(): JSX.Element {
  const session = useSession();
  const navigate = useNavigate();

  /*
   * ⚠ З'єднання (`UI-09`) — СЕКЦІЄЮ під сутностями, а не вкладкою `?tab=`:
   * обидва переліки потрібні разом (лічильник сутностей у з'єднанні читається
   * поруч із самими сутностями), а вкладка ховала б один із них.
   *
   * ⚠ Секція читає `?panel=`, тобто потребує маршрутизатора. У застосунку він
   * є завжди; тести, що рендерять цю сторінку, обгортають її в
   * `MemoryRouter`.
   */

  const sources = useQuery({
    queryKey: ['sources'],
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  /*
   * ⛔ `U-09`, те саме правило, що встановлено в `U-08`: на екрані одночасно
   * видно рівно ОДИН порожній стан — той, що пояснює найближчу перешкоду.
   *
   * На чистій базі ця сторінка показувала ТРИ поспіль: «No collection sources
   * configured», «No connections configured», «No collection runs». Причинний
   * порядок між ними жорсткий і зворотний до візуального: сутність збору
   * належить З'ЄДНАННЮ, прогін належить сутності. Отже найближча перешкода —
   * «з'єднань немає», і саме її розділ (єдиний, що має власну дію «New
   * connection») лишається на екрані сам; два підпорядковані мовчать.
   *
   * ⚠ Той самий ключ запиту, що й у `DataSourcesTable` — react-query віддає
   * один і той самий кеш, другого звернення до сервера тут немає.
   *
   * ⚠ «Дані приїхали І не порожні»: поки перелік з'єднань у дорозі або
   * відмовив, стан показує сам розділ з'єднань, а не три заглушки поспіль.
   */
  const connections = useQuery({ queryKey: DataSourcesQueryKey, queryFn: listDataSources });

  const hasConnections = connections.data !== undefined && connections.data.length > 0;

  /*
   * ⛔ Підпорядкований розділ мовчить лише тоді, коли йому СВОГО показати
   * нічого. Перша редакція цього правила ховала сутності за самою лише
   * відсутністю з'єднань — і разом із заглушкою ховала РЕАЛЬНІ рядки, коли
   * сервер віддав сутності при порожньому переліку з'єднань (так будують
   * світ `SourcesPage.perRowCollect/inactiveA11y/runStatusTone`). Перешкода
   * «з'єднань немає» найближча лише для ПОРОЖНЬОГО розділу; розділ із даними
   * показує дані, хай би що казав сусід.
   */
  const hasEntities = sources.data !== undefined && sources.data.length > 0;

  const showSubordinate = hasConnections || hasEntities;

  // L9-18: під симуляцією збір (POST) сервер однаково відхилить — кнопок «Collect» тоді немає.
  const mayCollect = can(session.data, 'Integration.Manage') && session.data?.isSimulation !== true;

  const collect = useMutation({
    mutationFn: (id: number) => {
      const to = new Date();
      const from = new Date(to.getTime() - 7 * 24 * 60 * 60 * 1000);

      return apiEnqueue(`/api/v1/sources/${id}/collect`, {
        fromUtc: from.toISOString(),
        toUtc: to.toISOString(),
      } satisfies CollectRequest);
    },
    onSuccess: (job) => {
      // ⚠ 202 з jobId: збір ходить по мережі до чужої системи, і його
      // тривалість визначає не наш код.
      // ⛔ Аудит-пас 8, lane6, п.8: людський вигляд у тості, сам `jobId` — не.
      const message = t('sources.queued', { job: humanizeJobId(job.jobId) });

      // P3 живого проходу: тост без шляху до задачі — людина не бачила, чим збір скінчився.
      // ⚠ Тости живуть ПОЗА `RouterProvider` (`App.tsx`), тож `Link` там без контексту —
      // перехід через `navigate` цієї сторінки. Без `System.ViewHealth` посилання — шлях у 403.
      if (!can(session.data, 'System.ViewHealth')) {
        showDone(message);
        return;
      }

      const to = `/admin/jobs?id=${encodeURIComponent(job.jobId)}`;
      const id = notifications.show({
        color: 'statusSuccess',
        closeButtonProps: notificationCloseButtonProps,
        message: (
          <Stack gap="xs">
            <Text size="sm">{message}</Text>
            <Anchor
              href={to}
              size="sm"
              onClick={(event) => {
                event.preventDefault();
                notifications.hide(id);
                navigate(to);
              }}
            >
              {t('registries.impact.openJob')}
            </Anchor>
          </Stack>
        ),
      });
    },
    // ⛔ `X-08`: тут стояв `error.message` — сирий `detail` сервера
    // (українською без `messageKey`). Той самий розбір, що й скрізь.
    onError: showApiError,
  });

  return (
    <ListPage
      header={{ title: t('sources.title') }}
      table={
        !showSubordinate ? null : (
        <Stack gap="sm" data-source-entities="">
        {/* ⛔ `U-09`: у розділу не було ні власного заголовка, ні дії — на
            відміну від «Connections» поруч, тож три таблиці поспіль читалися
            як одна зламана. Заголовок того ж рівня, що й у сусідніх розділів
            (`DataSourcesTable`, `CollectionRunsPanel`): `order={2}`
            `size="h4"`.

            ⚠ Рядок каталогу той самий, яким уже підписаний лічильник
            сутностей у переліку з'єднань (`sources.entities`) — один термін
            на одну річ; новий ключ під те саме слово завів би другий. */}
        <Title order={2} size="h4">
          {t('sources.entities')}
        </Title>

        <DataTable<SourceEntityStatus>
          columns={[
            {
              key: 'entity',
              label: t('sources.entity'),
              minWidth: 220,
              sortValue: (source) => sourceEntityLabel(source),
              render: (source) => (
                <>
                  {/* PI-FLOW-A: атрибут — з власником (`елемент › атрибут`), а не голе ім'я. */}
                  {sourceEntityLabel(source)}
                  {!source.isActive && (
                    <Badge ml="xs" size="xs" variant="outline" color="gray">
                      {t('sources.inactive')}
                    </Badge>
                  )}
                  <Text size="xs" c="dimmed">
                    {source.entityPath ?? source.code}
                  </Text>
                </>
              ),
            },
            {
              key: 'transport',
              label: t('sources.transport'),
              render: (source) => <Badge variant="light">{source.transport}</Badge>,
            },
            {
              key: 'lastRun',
              label: t('sources.lastRun'),
              sortValue: (source) => source.lastRun?.status ?? null,
              render: (source) =>
                source.lastRun === null ? (
                  <Text c="dimmed">{t('sources.never')}</Text>
                ) : (
                  <Group gap="xs">
                    {/* ⛔ Тут стояло `status === 'Succeeded' ? statusSuccess :
                        statusWarning` — тобто ПРОВАЛ збору (`Failed`)
                        малювався попередженням, тим самим кольором, що й
                        часткова відповідь (`Degraded`). Оператор бачив
                        «жовтеньке» там, де даних немає зовсім. */}
                    <StatusBadge kind="collectionRun" state={source.lastRun.status} />
                    <Text size="xs">{source.lastRun.pointsRetrieved}</Text>
                  </Group>
                ),
            },
            {
              key: 'oldestGap',
              label: t('sources.gap'),
              render: (source) =>
                source.oldestGap === null ? (
                  <Text c="dimmed">—</Text>
                ) : (
                  <Badge color="statusError" variant="light" miw="fit-content" tt="none">
                    {/* ⚠ Година ПОТРІБНА, тобто не `dateOnly`. Клітинка
                        відповідає на «з якого моменту даних немає», а
                        відповідь на неї — дія в сусідній клітинці: збір за
                        вікно. Прогалина шукається за 45 днів назад
                        (`CollectionStore.GapLookbackDays`), і найсвіжіша
                        починається СЬОГОДНІ: без години «19 вер.» читалося б
                        як «увесь день порожній», хоча порожні дві години.

                        ⚠ Гілка `null` лишається своя, а не `fallback` самого
                        `Timestamp`: «покриття суцільне» — це добра новина, і
                        малювати її тим самим червоним бейджем, що й
                        прогалину, означало б збрехати кольором. */}
                    <Timestamp value={source.oldestGap} />
                  </Badge>
                ),
            },
            {
              key: 'actions',
              label: '',
              sortable: false,
              render: (source) =>
                // L9-18: див. `mayCollect` вище.
                mayCollect ? (
                  <Button
                    size="xs"
                    variant="default"
                    // ⛔ Аудит 2026-09-16 §10.8: тут стояло голе
                    // `collect.isPending` — ОДНЕ значення однієї мутації на
                    // весь перелік. Збір одного джерела крутив спінер на ВСІХ
                    // кнопках і — через `disabled: disabled || loading`
                    // (`Button.mjs` Mantine) — блокував збір решти.
                    loading={collect.isPending && collect.variables === source.id}
                    onClick={() => collect.mutate(source.id)}
                  >
                    {t('sources.collect')}
                  </Button>
                ) : null,
            },
          ]}
          rows={sources.data}
          rowKey={(source) => String(source.id)}
          isPending={sources.isPending}
          error={sources.error}
          onRetry={() => void sources.refetch()}
          /* ⛔ AC-11: розділ видно лише коли з'єднання Є (або є сутності), тож «No collection sources configured»
              поруч із активним з'єднанням суперечило йому. З'єднання буває й не для збору (напр. лише склад газу). */
          emptyTitle={t('sources.entitiesEmpty')}
          emptyHint={t('sources.entitiesEmptyHint')}
          /*
           * ⚠ `opacity={0.5}` на рядку неактивного джерела НЕ перенесено, і це
           * свідоме рішення, а не втрата при переїзді. Прозорість 50 % ділить
           * контраст тексту навпіл — тобто робить рівно протилежне тому, задля
           * чого `UI-01` піднімав `borderStrong` з 1.53:1 до 3.17:1. Сенс
           * «джерело вимкнене» несуть два канали, що лишилися: бейдж
           * `sources.inactive` у першій колонці (видимий) і `rowLabel` нижче
           * (чутний). Третій канал, який псує читабельність, зайвий.
           *
           * ⛔ `rowLabel` — не косметика: зчитувач екрана не читає прозорості,
           * і до цієї правки неактивне джерело звучало б так само, як активне,
           * якби бейджа не було.
           */
          rowLabel={(source) =>
            source.isActive
              ? null
              : `${source.displayName ?? source.code} — ${t('sources.inactive')}`
          }
        />
        </Stack>
        )
      }
    >
      <DataSourcesTable />

      {/*
       * ⚠ Журнал прогонів (ФВ-5.23) — секцією тут, а не власним маршрутом:
       * право те саме, що вже відкриває цю сторінку (`Integration.View` АБО
       * `Integration.Manage`), і власний маршрут ввів би новий `labelKey` у
       * `routes.ts`, якого нема куди дописати в сторожа
       * `EndpointCoverageTests.RouteLabelKeys` (деталь — `CollectionRunsPanel.tsx`).
       */}
      {/* ⛔ `U-09`: журнал прогонів підпорядкований з'єднанням двічі —
          прогін не існує без сутності, сутність не існує без з'єднання. Доки
          з'єднань немає, свого порожнього стану він не показує. */}
      {/* ✎ fx-admin-polish-2 AC-2 (B-17): таблиця з'єднань не впритул до заголовка журналу - відступ над секцією. */}
      {showSubordinate && (
        <Box mt="lg" data-collection-runs-section="">
          <CollectionRunsPanel />
        </Box>
      )}

      {/* ІНТ-3.3, D-118: зібране, що не лягло в комірки. Підпорядковане тим
          самим умовам, що й журнал прогонів: події без сутності не буває. */}
      {showSubordinate && <CoverageEventsPanel />}
    </ListPage>
  );
}
