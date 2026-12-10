import { useEffect, useState, type JSX } from 'react';
import { preloadScriptEditorWhenIdle } from '@/features/methodologyScript/preloadScriptEditor';
import {
  Badge,
  Button,
  Code,
  Group,
  Menu,
  ScrollArea,
  Select,
  Stack,
  Table,
  Text,
  TextInput,
  Tooltip,
} from '@mantine/core';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type {
  MethodologyDto,
  MethodologyKind,
  SimulateMethodologyRequest,
  SimulationResultDto,
} from '@/api/types';
import { createMethodology } from '@/features/methodologies/api';
import { currentScriptVersion, scriptVersions, todayIso } from '@/features/methodologies/newVersionEngine';
import { formatCount } from '@/shared/format';
import { localized } from '@/shared/i18n/localized';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { PageHeader } from '@/shared/ui/PageHeader';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { methodologyMatches, methodologyTitle, versionBadge } from '@/features/methodologies/versionModeLabels';
import { FilterBar } from '@/shared/ui/FilterBar';
import { RenameMethodologyDialog, type RenameTarget } from '@/features/methodologies/RenameMethodologyDialog';
import { useUrlState } from '@/shared/ui/useUrlState';
import { useMethodologyPackage } from '@/features/methodologies/package/MethodologyPackageLauncher';

/** Версія-скрипт, яку відкриває головна кнопка рядка: чинна сьогодні (перелік містить лише опубліковані). */
function listedEditorTarget(methodology: MethodologyDto): MethodologyDto['versions'][number] | undefined {
  return currentScriptVersion(methodology.versions, todayIso());
}

/**
 * Перелік методологій: заведення, прогін без запису, вхід у редактор поточної версії-скрипта й у перелік версій
 * (✎ P-1124-1: імпорт пакета формул прибрано — формульний авторинг виведено).
 *
 * ⛔ L9-43: публікації тут БІЛЬШЕ НЕМАЄ — і це не втрата. Перелік за побудовою
 * містить лише ОПУБЛІКОВАНІ версії (`ListMethodologiesHandler.Map` відкидає
 * решту), тож кнопка «Опублікувати» з умовою `status !== 'Published'` не
 * з'являлась ніколи, а з нею мертвими були діалог причини/дати, мутація й
 * діалог diff. Публікація з причиною, датою чинності й diff результатів живе
 * на екрані версій (`MethodologyVersionsPage.tsx`) — там, де версію доводять
 * до готовності.
 */
export function MethodologiesPage(): JSX.Element {
  // ✎ P-1124-1 (замір 25.11): головна кнопка рядка веде в редактор скрипта — Monaco прогрівається у вільний час.
  useEffect(() => preloadScriptEditorWhenIdle(), []);

  const queryClient = useQueryClient();
  const session = useSession();
  // Заведення методології з нуля: доти ідентифікатор методології не було
  // звідки взяти взагалі, і конфігуратор версій працював лише над тим, що
  // завіз офлайновий генератор тестових даних.
  const [creating, setCreating] = useState(false);
  const [code, setCode] = useState('');
  const [name, setName] = useState('');
  const [kind, setKind] = useState<MethodologyKind>('DataDriven');
  const [group, setGroup] = useState('');
  // ✎ DOCUX (огляд UI 27.11): 100+ методологій без пошуку — поле пошуку за кодом і назвою, значення в адресі (як Registries).
  const [query] = useUrlState('q');

  // Яку версію проганяємо; `null` — діалог симуляції закритий.
  const [simulating, setSimulating] = useState<{ id: number; versionId: number } | null>(null);
  const [simulationPeriod, setSimulationPeriod] = useState(currentPeriodKey());
  const [simulationResult, setSimulationResult] = useState<SimulationResultDto | null>(null);
  // ✎ AC-15: методології з розгорнутим переліком попередніх версій.
  const [expanded, setExpanded] = useState<ReadonlySet<number>>(new Set());
  // ✎ ms-rename: яку методологію перейменовуємо; `null` — діалог закритий.
  const [renaming, setRenaming] = useState<RenameTarget | null>(null);

  const methodologies = useQuery({
    queryKey: queryKeys.methodologies.list(),
    queryFn: () => apiFetch<MethodologyDto[]>('/api/v1/methodologies'),
  });

  const methodologyPackage = useMethodologyPackage(methodologies.data);

  const create = useMutation({
    mutationFn: () =>
      createMethodology({
        code,
        nameL10n: { en: name },
        kind,
        group: group.trim() === '' ? null : group,
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.methodologies.list() });
      setCreating(false);
      setCode('');
      setName('');
      setGroup('');
      showDone(t('methodologies.created'));
    },
    onError: showApiError,
  });

  // ⚠ `ФВ-14.26`: спінер на кнопці — лише після 100 мс дії, не з першого кадру.
  const createLoading = usePendingLoading(create.isPending);

  /**
   * Прогін методології без запису (`ФВ-13.5`).
   *
   * ⛔ Дії не було в інтерфейсі (`A7-39`), і саме вона відповідає на
   * питання, заради якого існує публікація: «що зміниться в числах».
   * Без неї єдиним способом дізнатися наслідок було опублікувати —
   * тобто зробити зміну незворотною до того, як її побачили.
   *
   * ⚠ Доступна з правом на ПЕРЕГЛЯД, а не на публікацію: прогін нічого не
   * зберігає, і ховати його за небезпечним правом означало б змусити
   * автора просити публікатора «просто подивитися».
   */
  const simulate = useMutation({
    mutationFn: (target: { id: number; versionId: number }) =>
      apiFetch<SimulationResultDto>(`/api/v1/methodologies/${target.id}/simulate`, {
        method: 'POST',
        body: JSON.stringify({
          methodologyVersionId: target.versionId,
          periodKey: simulationPeriod,
        } satisfies SimulateMethodologyRequest),
      }),
    onSuccess: setSimulationResult,
    onError: showApiError,
  });

  const simulateLoading = usePendingLoading(simulate.isPending);

  /**
   * ✎ AC-15/16: рядок версії — номер, режими словами й «Simulate». Без рівня («CONFIGURATION» — внутрішня драбина
   * виразності, читачу переліку нічого не каже) і без дати набуття чинності: дата — службова (за нею сервер вибирає
   * версію на період, і в імпортованих версіях вона штучна), її місце — таблиця версій методології.
   */
  const versionRow = (
    methodology: MethodologyDto,
    version: MethodologyDto['versions'][number],
    withSimulate = true,
  ): JSX.Element => (
    <Group key={version.id} gap="xs" data-methodology-version={version.id}>
      <Badge variant={version.status === 'Published' ? 'filled' : 'light'}>{version.versionNumber}</Badge>
      {/* ⚠ Режим і рівень трасування видно поруч із версією: саме вони визначають, чи зміняться числа при
          публікації, і саме їх порівнюють у diff публікації. Слова — ті самі, що в `versionModes` (DOCUX). */}
      {(() => {
        // B-16: коротка назва режиму замість Legacy numbers · trace: errors only; повна розшифровка — у підказці.
        const modes = versionBadge({ numericMode: version.numericMode, traceLevel: version.traceLevel });
        return (
          <Tooltip label={modes.hint} multiline w={320} withArrow disabled={modes.hint.length === 0}>
            <Badge variant="outline" size="sm" tt="none" tabIndex={0} data-version-modes="">
              {modes.label}
            </Badge>
          </Tooltip>
        );
      })()}
      {/* ⚠ Прогін доступний для БУДЬ-ЯКОЇ версії, і опублікованої теж: питання «що дала б ця версія на цьому
          періоді» законне й після публікації — саме так звіряють розбіжність. */}
      {withSimulate && can(session.data, 'Calculation.View') && (
        <Button size="xs" variant="subtle" onClick={() => setSimulating({ id: methodology.id, versionId: version.id })}>
          {t('methodologies.simulate')}
        </Button>
      )}
    </Group>
  );

  return (
    <>
      <PageHeader
        title={t('methodologies.title')}
        actions={
          <Group gap="xs">
            {/* ✎ 24.11 («має бути тільки наш новий редактор»): імпорт пакета з AF заводив ФОРМУЛЬНІ чернетки — кнопку
                прибрано разом із формульним рушієм в інтерфейсі; пакет лишається серверним шляхом інструментів. */}
            {/* Пакет скриптових методологій (v2): експорт вибраних версій одним файлом та імпорт чернетками з планом. */}
            {methodologyPackage.canExport && (
              <Button variant="default" onClick={methodologyPackage.openExport} data-testid="methodology-package-export">
                {t('methodologyPackage.exportAction')}
              </Button>
            )}
            {methodologyPackage.canImport && (
              <Button variant="default" onClick={methodologyPackage.openImport} data-testid="methodology-package-import">
                {t('methodologyPackage.importAction')}
              </Button>
            )}
            {can(session.data, 'Calculation.EditFormula') && (
              <Button variant="default" onClick={() => setCreating(true)}>
                {t('methodologies.newMethodology')}
              </Button>
            )}
          </Group>
        }
      />
      <AsyncBoundary<MethodologyDto[]>
        isPending={methodologies.isPending}
        error={methodologies.error}
        data={methodologies.data}
        isEmpty={(all) => all.length === 0}
        emptyTitle={t('methodologies.empty')}
        emptyHint={t('methodologies.emptyHint')}
        skeleton="table"
        onRetry={() => void methodologies.refetch()}
      >
        {(all) => {
          const shown = all.filter((methodology) => methodologyMatches(query ?? '', localized(methodology.nameL10n), methodology.code));
          return (
        <>
        <FilterBar
          search={{ label: t('methodologies.search'), placeholder: t('methodologies.searchPlaceholder') }}
          clearLabel={t('filters.clear')}
        />
        {shown.length === 0 && (
          <Text c="dimmed" data-methodologies-no-match="">
            {t('methodologies.searchNoMatches')}
          </Text>
        )}
        <Table striped className="ecr-sticky-head">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('methodologies.code')}</Table.Th>
              <Table.Th>{t('methodologies.versions')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {shown.map((methodology) => {
              // ✎ DOCUX: назва = код — код один раз, а не «ECW_C05_01 (ECW_C05_01)».
              const title = methodologyTitle(localized(methodology.nameL10n), methodology.code);
              return (
              <Table.Tr key={methodology.id} data-methodology-row={methodology.code}>
                <Table.Td>
                  {title.name}
                  {title.code !== null && (
                    <>
                      {' '}
                      <Text span c="dimmed">
                        ({title.code})
                      </Text>
                    </>
                  )}
                </Table.Td>
                <Table.Td>
                  <Group gap="xs">
                    {/* ⛔ Вхід у конфігуратор версій. Без нього чернетки не
                        видно НІДЕ: цей перелік за побудовою показує лише
                        опубліковані версії — те, чим рахують, — і кнопка
                        «Опублікувати» поруч стояла для версій, яких він не
                        містить (`ФВ-9.15`). */}
                    {/* ✎ P-1124-1 (24.11, «має бути тільки наш новий редакор»): головний вхід — редактор поточної
                        версії-скрипта; формульних версій у переліку немає (лише в базі). */}
                    {listedEditorTarget(methodology) !== undefined && (
                      <Button
                        size="xs"
                        component={Link}
                        to={`/admin/methodologies/${String(methodology.id)}/versions/${String(listedEditorTarget(methodology)?.id)}/script`}
                      >
                        {t('methodologyScript.versions.openEditor')}
                      </Button>
                    )}

                    {(() => {
                      // ✎ AC-15: у переліку — лише чинна версія; решта — за «N earlier versions».
                      const versions = scriptVersions(methodology.versions);
                      const current = listedEditorTarget(methodology) ?? versions[0];
                      const earlier = versions.filter((version) => version.id !== current?.id);
                      const open = expanded.has(methodology.id);
                      return (
                        <>
                          {current !== undefined && versionRow(methodology, current, false)}
                          {/* B-16: основна дія — редактор; решта (версії, прогін) — у меню «More», а не п'ять кнопок поспіль. */}
                          <Menu shadow="md" position="bottom-end" withinPortal>
                            <Menu.Target>
                              <Button size="xs" variant="default" rightSection={<span aria-hidden="true">▾</span>} data-methodology-more="">
                                {t('methodologies.moreActions')}
                              </Button>
                            </Menu.Target>
                            <Menu.Dropdown>
                              <Menu.Item component={Link} to={`/admin/methodologies/${String(methodology.id)}/versions`}>
                                {t('methodologies.versionsTitle')}
                              </Menu.Item>
                              {current !== undefined && can(session.data, 'Calculation.View') && (
                                <Menu.Item onClick={() => setSimulating({ id: methodology.id, versionId: current.id })}>
                                  {t('methodologies.simulate')}
                                </Menu.Item>
                              )}
                              {/* ✎ ms-rename (08.12): одна назва на всі мови; право — те саме, що на правку методології. */}
                              {can(session.data, 'Calculation.EditFormula') && (
                                <Menu.Item
                                  data-methodology-rename=""
                                  onClick={() => setRenaming({ id: methodology.id, code: methodology.code, name: title.name })}
                                >
                                  {t('methodologies.rename')}
                                </Menu.Item>
                              )}
                            </Menu.Dropdown>
                          </Menu>
                          {/* ✎ b12-ui-polish AC-2: бібліотека без версій (перенесена/порожня) — пояснення, а не порожній рядок. */}
                          {current === undefined && (
                            <Text size="sm" c="dimmed" data-methodology-no-versions="">
                              {t('methodologies.noVersions')}
                            </Text>
                          )}
                          {earlier.length > 0 && (
                            <Button
                              size="xs"
                              variant="subtle"
                              aria-expanded={open}
                              data-earlier-versions={earlier.length}
                              onClick={() =>
                                setExpanded((previous) => {
                                  const next = new Set(previous);
                                  if (next.has(methodology.id)) next.delete(methodology.id);
                                  else next.add(methodology.id);
                                  return next;
                                })
                              }
                            >
                              {open
                                ? t('methodologies.hideEarlierVersions')
                                : formatCount(earlier.length, 'methodologies.earlierVersions')}
                            </Button>
                          )}
                          {open && earlier.map((version) => versionRow(methodology, version))}
                        </>
                      );
                    })()}
                  </Group>
                </Table.Td>
              </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
        </>
          );
        }}
      </AsyncBoundary>

      <ResizableModal
        sizeKey="methodology.new"
        guard
        opened={creating}
        onClose={() => setCreating(false)}
        title={t('methodologies.newMethodologyTitle')}
      >
        <Stack gap="sm">
          <TextInput
            label={t('methodologies.code')}
            description={t('methodologies.methodologyCodeHint')}
            value={code}
            onChange={(event) => setCode(event.currentTarget.value)}
            data-autofocus
          />

          <TextInput
            label={t('methodologies.name')}
            value={name}
            onChange={(event) => setName(event.currentTarget.value)}
          />

          {/* ⛔ Природа методології — несуче поле, а не описове. `Bespoke`-модулі
              правила прив'язки не мають у принципі, а `Library` не рахує ні для
              кого — і саме на цьому тримається перевірка публікації. */}
          <Select
            label={t('methodologies.kind')}
            description={t('methodologies.kindHint')}
            allowDeselect={false}
            value={kind}
            data={[
              { value: 'DataDriven', label: t('methodologies.kind.DataDriven') },
              { value: 'Bespoke', label: t('methodologies.kind.Bespoke') },
              { value: 'Library', label: t('methodologies.kind.Library') },
            ]}
            onChange={(value) =>
              setKind(value === 'Bespoke' ? 'Bespoke' : value === 'Library' ? 'Library' : 'DataDriven')
            }
          />

          <TextInput
            label={t('methodologies.group')}
            description={t('methodologies.groupHint')}
            value={group}
            onChange={(event) => setGroup(event.currentTarget.value)}
          />

          <Group justify="flex-end">
            <Button variant="default" onClick={() => setCreating(false)} data-testid="methodology-new-cancel">
              {t('common.cancel')}
            </Button>
            <Button
              disabled={code.trim().length === 0 || name.trim().length === 0}
              loading={createLoading}
              onClick={() => {
                // ⛔ B149 (KIT §6.9): діалог змонтований завжди, «Cancel» форму не скидає — кнопка закритого `Modal`
                // (~200 мс у DOM) заводила методологію вже після відмови.
                if (!creating || create.isPending) return;
                create.mutate();
              }}
            >
              {t('methodologies.create')}
            </Button>
          </Group>
        </Stack>
      </ResizableModal>

      <RenameMethodologyDialog target={renaming} onClose={() => setRenaming(null)} />
      {methodologyPackage.dialog}

      <ResizableModal
        sizeKey="methodology.simulate"
        opened={simulating !== null}
        onClose={() => {
          setSimulating(null);
          setSimulationResult(null);
        }}
        title={t('methodologies.simulate')}
        size="lg"
      >
        {/* ⛔ UI-06: `NumberInput` → `PeriodPicker` (`DIRECTIVE-15-FRONTEND.md:129`).
            `simulationPeriod` — локальний стан діалогу, ніколи не `null`
            (стартує з `currentPeriodKey()`); `value ?? simulationPeriod`
            зберігає стару поведінку очищеного поля — лишає попередній вибір.

            ⚠ `description` тут раніше ніс `methodologies.simulatePeriodHint`
            («нічого не зберігається»), а `PeriodPicker` власний `description`
            уже віддає під підпис періоду мовою інтерфейсу — тексти не можуть
            стояти в одному місці одночасно. Підказка не загублена, а винесена
            окремим рядком під контролом.

            ⚠ `data-autofocus` НЕ перенесено: `PeriodPicker` не проксує довільні
            HTML-атрибути на внутрішній `NumberInput` (лише `id`), а розширювати
            його API заради одного місця — поза межами цього завдання. Судження:
            втрата дрібна (перший фокус у діалозі просто не встановлюється
            автоматично), задокументовано тут і в звіті PR. */}
        <PeriodPicker
          value={simulationPeriod}
          onChange={(value) => setSimulationPeriod(value ?? simulationPeriod)}
        />
        <Text size="xs" c="dimmed" mt="xs">
          {t('methodologies.simulatePeriodHint')}
        </Text>

        <Button
          mt="md"
          loading={simulateLoading}
          onClick={() => {
            // ⛔ L9-37: спінер (`usePendingLoading`) з'являється лише після 100 мс —
            // до того кнопка активна, і подвійний клік/Enter слав два прогони.
            if (simulate.isPending) return;
            if (simulating !== null) simulate.mutate(simulating);
          }}
        >
          {t('methodologies.run')}
        </Button>

        {simulationResult !== null && (
          <Stack gap="xs" mt="md">
            <Text fw={600}>{t('methodologies.outputs')}</Text>
            <Table striped withTableBorder>
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{t('methodologies.output')}</Table.Th>
                  <Table.Th>{t('methodologies.value')}</Table.Th>
                  <Table.Th>{t('methodologies.diff')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {Object.entries(simulationResult.outputs).map(([key, value]) => (
                  <Table.Tr key={key}>
                    <Table.Td>{key}</Table.Td>
                    <Table.Td>{value}</Table.Td>
                    {/* ⛔ Розбіжність із опублікованою версією — головна
                        колонка цієї таблиці. Саме вона відповідає на
                        питання «чи зміняться числа», заради якого прогін і
                        робиться; самі значення без неї нічого не кажуть. */}
                    <Table.Td>{simulationResult.diffWithPublished[key] ?? '—'}</Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>

            {simulationResult.trace.length > 0 && (
              <>
                <Text fw={600}>{t('methodologies.trace')}</Text>
                {/* ⚠ Трасування показується як є і не форматується: це
                    послідовність кроків обчислення, і будь-яка «краса» тут
                    заважає звірити її з формулою. */}
                <ScrollArea h={200}>
                  <Code block>{simulationResult.trace.join('\n')}</Code>
                </ScrollArea>
              </>
            )}
          </Stack>
        )}
      </ResizableModal>
    </>
  );
}

/**
 * Поточний період як `Year*100 + Sequence` (R-A6).
 *
 * ⚠ Лише **початкове значення поля**: справжній поточний період задає
 * календар проєкту, і в квартальному номер місяця йому не дорівнює.
 */
function currentPeriodKey(): number {
  const now = new Date();

  return now.getUTCFullYear() * 100 + (now.getUTCMonth() + 1);
}
