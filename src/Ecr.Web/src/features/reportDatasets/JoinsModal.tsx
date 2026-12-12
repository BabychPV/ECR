import type { JSX } from 'react';
import { ActionIcon, Alert, Autocomplete, Button, Card, Checkbox, Group, Modal, Select, SimpleGrid, Stack, Text, TextInput, Title } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { checkDatasetJoin, useJoinColumns, useJoinTargetColumns } from './api';
import {
  addJoin,
  HEADER_JOIN_ALIAS,
  isValidJoinAlias,
  joinsOf,
  joinUsage,
  MAX_JOINS_PER_SOURCE,
  nextJoinAlias,
  removeJoin,
  updateJoin,
  type DatasetJoinKind,
  type DatasetJoinSpec,
  type DatasetSourceColumn,
  type DatasetSpec,
} from './draftModel';
import {
  calcPermitJoinKeys,
  permitJoinKeys,
  permitTableOptions,
  targetCodeOptions,
  useJoinTargetLists,
  type JoinTargetOption,
  type PermitKeyCandidate,
} from './joinTargets';
import { sourceTitle } from './MappingMatrix';

/** Режим ключа дозволу: дозвіл, чинний на кінець місяця/періоду (як у `rpt.v_DocumentCellsByPermit`). */
export const AS_OF_PERIOD_END = 'periodEnd';

/** Ключ самого дозволу: веде на запис дозволу (`_EntryId`) чи на дозвіл рядка його таблиці (`_PermitId`). */
function isPermitKey(key: { readonly target: string }): boolean {
  return key.target === '_EntryId' || key.target === '_PermitId';
}

const JoinKinds: readonly DatasetJoinKind[] = ['PermitHeader', 'PermitTable', 'Registry', 'TemplateTable'];

/** Підпис підказки: код і, якщо є, назва мовою користувача. */
function optionLabel(options: readonly JoinTargetOption[], code: string): string {
  const name = options.find((item) => item.code === code)?.name ?? '';
  return name.length > 0 && name !== code ? `${code} · ${name}` : code;
}

function kindLabel(kind: DatasetJoinKind): string {
  switch (kind) {
    case 'PermitHeader':
      return t('reportDatasets.joins.kind.permitHeader');
    case 'PermitTable':
      return t('reportDatasets.joins.kind.permitTable');
    case 'Registry':
      return t('reportDatasets.joins.kind.registry');
    case 'TemplateTable':
      return t('reportDatasets.joins.kind.templateTable');
  }
}

/** Код цілі приєднання: тип дозволу, реєстр або аркуш іншої таблиці документа — залежно від виду. */
export function joinTargetCode(join: DatasetJoinSpec): string {
  switch (join.kind) {
    case 'Registry':
      return join.target.registry ?? '';
    case 'TemplateTable':
      return join.target.sheet ?? '';
    default:
      return join.target.permitType ?? '';
  }
}

function targetCodeLabel(kind: DatasetJoinKind): string {
  switch (kind) {
    case 'Registry':
      return t('reportDatasets.joins.registry');
    case 'TemplateTable':
      return t('reportDatasets.joins.sheet');
    default:
      return t('reportDatasets.joins.permitType');
  }
}

function withTargetCode(join: DatasetJoinSpec, text: string): DatasetJoinSpec['target'] {
  switch (join.kind) {
    case 'Registry':
      return { registry: text };
    case 'TemplateTable':
      return { ...join.target, sheet: text };
    default:
      return { ...join.target, permitType: text };
  }
}

function columnOptions(columns: readonly DatasetSourceColumn[] | undefined): { value: string; label: string }[] {
  return (columns ?? []).map((column) => ({ value: column.name, label: `${column.name} · ${column.typeName}` }));
}

/** Залишає поточне значення у виборі, навіть коли вʼюха його (ще) не має — інакше поле виглядало б порожнім. */
function withCurrent(options: { value: string; label: string }[], current: string): { value: string; label: string }[] {
  return current.length === 0 || options.some((option) => option.value === current) ? options : [...options, { value: current, label: current }];
}

function JoinCard({
  datasetId,
  ordinal,
  index,
  join,
  duplicateAlias,
  usage,
  templateCode,
  sourceColumns,
  permitKeys,
  canCheck,
  readOnly,
  allowAsOf,
  calc = false,
  onUpdate,
  onRemove,
}: {
  readonly datasetId: number;
  readonly ordinal: number;
  readonly index: number;
  readonly join: DatasetJoinSpec;
  readonly duplicateAlias: boolean;
  readonly usage: number;
  readonly templateCode: string;
  readonly sourceColumns: readonly DatasetSourceColumn[] | undefined;
  /** Кандидати ключа дозволу з опису джерела; перший — той, що бере застосунок. */
  readonly permitKeys?: readonly PermitKeyCandidate[] | null | undefined;
  readonly canCheck: boolean;
  readonly readOnly: boolean;
  /** «Факт за дозволом» уже бере дозвіл за датою — режим «на кінець місяця» там зайвий. */
  readonly allowAsOf: boolean;
  /** Джерело «Зовнішній розрахунок»: немає шапки документа й інших таблиць документа, дозвіл — за `_PermitId` рядка. */
  readonly calc?: boolean;
  readonly onUpdate: (patch: Partial<DatasetJoinSpec>) => void;
  readonly onRemove: () => void;
}): JSX.Element {
  const code = joinTargetCode(join);
  const withTable = join.kind === 'PermitTable' || join.kind === 'TemplateTable';
  // Підказки кодів: типи дозволів і реєстри. Для «іншої таблиці документа» їх немає — там аркуш і таблиця шаблону.
  const lists = useJoinTargetLists(!readOnly && join.kind !== 'TemplateTable');
  const codeOptions = targetCodeOptions(lists, join.kind);
  const tableOptions = join.kind === 'PermitTable' ? permitTableOptions(lists, code) : [];
  const target = useJoinTargetColumns(join, templateCode);
  const usesHeader = join.keys.some((key) => key.from === HEADER_JOIN_ALIAS);
  const header = useJoinColumns(null, usesHeader ? templateCode : '', null);
  const cardinality = useMutation({ mutationFn: () => checkDatasetJoin(datasetId, ordinal, join.alias), meta: { handled: true } });
  const cardinalityLoading = usePendingLoading(cardinality.isPending);
  const n = index + 1;

  const aliasError = !isValidJoinAlias(join.alias)
    ? t('reportDatasets.joins.aliasInvalid')
    : duplicateAlias
      ? t('reportDatasets.joins.aliasTaken')
      : undefined;

  const setKeys = (keys: DatasetJoinSpec['keys']): void => onUpdate({ keys });

  return (
    <Card withBorder data-dataset-join="">
      <Stack gap="sm">
        <Group justify="space-between" align="flex-start">
          <Title order={3} size="h5">
            {t('reportDatasets.joins.joinN', { n })}
          </Title>
          {!readOnly && (
            <ActionIcon variant="subtle" color="statusError" aria-label={t('reportDatasets.joins.remove', { alias: join.alias })} onClick={onRemove}>
              <span aria-hidden="true">×</span>
            </ActionIcon>
          )}
        </Group>

        <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="sm">
          <TextInput
            label={t('reportDatasets.joins.alias')}
            description={t('reportDatasets.joins.aliasHint')}
            readOnly={readOnly}
            value={join.alias}
            error={aliasError}
            onChange={(event) => onUpdate({ alias: event.currentTarget.value })}
          />
          <Select
            label={t('reportDatasets.joins.kind')}
            allowDeselect={false}
            readOnly={readOnly}
            data={JoinKinds.filter((kind) => !calc || kind !== 'TemplateTable').map((kind) => ({ value: kind, label: kindLabel(kind) }))}
            value={join.kind}
            onChange={(value) => {
              const kind = JoinKinds.find((item) => item === value) ?? 'PermitHeader';
              // Інша вʼюха — інші колонки: стара ціль і ключі до неї вже ні до чого.
              // Дозвіл одразу отримує ключ за правилом застосунку (рядок, інакше шапка); його можна змінити.
              onUpdate({ kind, target: {}, keys: calc ? calcPermitJoinKeys(kind) : permitJoinKeys(kind, permitKeys, HEADER_JOIN_ALIAS) });
            }}
          />
          <Autocomplete
            label={targetCodeLabel(join.kind)}
            readOnly={readOnly}
            data={codeOptions.map((item) => item.code)}
            renderOption={({ option }) => optionLabel(codeOptions, option.value)}
            value={code}
            onChange={(value) => onUpdate({ target: withTargetCode(join, value) })}
          />
          {withTable && (
            <Autocomplete
              label={t('reportDatasets.joins.table')}
              readOnly={readOnly}
              data={tableOptions.map((item) => item.code)}
              renderOption={({ option }) => optionLabel(tableOptions, option.value)}
              value={join.target.table ?? ''}
              onChange={(value) => onUpdate({ target: { ...join.target, table: value } })}
            />
          )}
        </SimpleGrid>

        {join.kind === 'TemplateTable' && (
          <Text size="sm" c="dimmed">
            {t('reportDatasets.joins.templateTableHint')}
          </Text>
        )}
        {target.data !== undefined && (
          <Text size="sm" c={target.data.exists ? 'dimmed' : 'statusWarning'}>
            {target.data.exists
              ? t('reportDatasets.joins.viewFound', { view: `rpt.${target.data.viewName}`, count: target.data.columns.length })
              : t('reportDatasets.joins.viewMissing', { view: `rpt.${target.data.viewName}` })}
          </Text>
        )}
        <ErrorAlert error={target.error} />
        {allowAsOf && (join.kind === 'PermitHeader' || join.kind === 'PermitTable') && (
          <Checkbox
            size="sm"
            label={t('reportDatasets.joins.asOfPeriodEnd')}
            description={t('reportDatasets.joins.asOfPeriodEndHint')}
            checked={join.keys.some((key) => isPermitKey(key) && key.asOf === AS_OF_PERIOD_END)}
            disabled={readOnly || !join.keys.some(isPermitKey)}
            onChange={(event) => {
              // Режим стосується лише ключа самого дозволу: ключ речовини чи іншої колонки таблиці дозволу історії не має.
              const asOf = event.currentTarget.checked ? AS_OF_PERIOD_END : null;
              setKeys(join.keys.map((key) => (isPermitKey(key) ? { ...key, asOf } : { ...key, asOf: null })));
            }}
          />
        )}

        <Stack gap="xs">
          <Text size="sm" fw={600}>
            {t('reportDatasets.joins.keys')}
          </Text>
          {join.keys.length === 0 && (
            <Text size="sm" c="dimmed">
              {t('reportDatasets.joins.noKeys')}
            </Text>
          )}
          {join.keys.map((key, keyIndex) => {
            const fromHeader = key.from === HEADER_JOIN_ALIAS;
            const k = keyIndex + 1;
            const patchKey = (patch: Partial<DatasetJoinSpec['keys'][number]>): void =>
              setKeys(join.keys.map((item, at) => (at === keyIndex ? { ...item, ...patch } : item)));
            return (
              <Group key={keyIndex} gap="xs" align="flex-end" wrap="wrap">
                <Select
                  size="xs"
                  miw={150}
                  label={t('reportDatasets.joins.keyFrom')}
                  aria-label={t('reportDatasets.joins.keyFromOf', { n: k })}
                  allowDeselect={false}
                  readOnly={readOnly}
                  data={[
                    { value: '', label: t('reportDatasets.joins.keyFromRow') },
                    { value: HEADER_JOIN_ALIAS, label: t('reportDatasets.map.fromHeader') },
                  ]}
                  value={fromHeader ? HEADER_JOIN_ALIAS : ''}
                  onChange={(value) => patchKey({ from: value === HEADER_JOIN_ALIAS ? HEADER_JOIN_ALIAS : null, source: '' })}
                />
                <Select
                  size="xs"
                  miw={200}
                  label={t('reportDatasets.joins.keySource')}
                  aria-label={t('reportDatasets.joins.keySourceOf', { n: k })}
                  searchable
                  readOnly={readOnly}
                  nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
                  data={withCurrent(columnOptions(fromHeader ? header.data?.columns : sourceColumns), key.source)}
                  value={key.source.length === 0 ? null : key.source}
                  onChange={(value) => patchKey({ source: value ?? '' })}
                />
                <Select
                  size="xs"
                  miw={200}
                  label={t('reportDatasets.joins.keyTarget')}
                  aria-label={t('reportDatasets.joins.keyTargetOf', { n: k })}
                  searchable
                  readOnly={readOnly}
                  nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
                  data={withCurrent(columnOptions(target.data?.exists === true ? target.data.columns : undefined), key.target)}
                  value={key.target.length === 0 ? null : key.target}
                  onChange={(value) => patchKey({ target: value ?? '' })}
                />
                {!readOnly && (
                  <ActionIcon
                    variant="subtle"
                    color="gray"
                    aria-label={t('reportDatasets.joins.keyRemove', { n: k })}
                    onClick={() => setKeys(join.keys.filter((_, at) => at !== keyIndex))}
                  >
                    <span aria-hidden="true">×</span>
                  </ActionIcon>
                )}
              </Group>
            );
          })}
          {!readOnly && (
            <Group>
              <Button size="xs" variant="default" onClick={() => setKeys([...join.keys, { source: '', target: '', from: null }])}>
                {t('reportDatasets.joins.keyAdd')}
              </Button>
            </Group>
          )}
        </Stack>

        <Text size="sm" c="dimmed">
          {usage === 0 ? t('reportDatasets.joins.unused') : t('reportDatasets.joins.usage', { count: usage })}
        </Text>

        <Group gap="xs" align="center">
          <Button
            size="xs"
            variant="default"
            disabled={!canCheck}
            loading={cardinalityLoading}
            onClick={() => {
              if (!cardinality.isPending) {
                cardinality.mutate();
              }
            }}
          >
            {t('reportDatasets.joins.check')}
          </Button>
          {!canCheck && (
            <Text size="xs" c="dimmed">
              {t('reportDatasets.joins.checkSaveFirst')}
            </Text>
          )}
        </Group>
        <ErrorAlert error={cardinality.error} />
        {cardinality.data !== undefined && !cardinality.isPending && (
          <Alert color={cardinality.data.duplicated > 0 ? 'statusError' : cardinality.data.unmatched > 0 ? 'statusWarning' : 'statusSuccess'}>
            <Stack gap="xs">
              <Text size="sm">
                {t('reportDatasets.joins.checkResult', {
                  rows: cardinality.data.sourceRows,
                  unmatched: cardinality.data.unmatched,
                  duplicated: cardinality.data.duplicated,
                })}
              </Text>
              {cardinality.data.duplicated > 0 && <Text size="sm">{t('reportDatasets.joins.checkDuplicated')}</Text>}
            </Stack>
          </Alert>
        )}
      </Stack>
    </Card>
  );
}

/**
 * Приєднання джерела (PLAN.md 14.2, 14.8): довідкові вʼюхи, з яких гілка бере додаткові колонки — шапка дозволу
 * (`rpt.pt_<Тип>`), таблиця типу дозволу (`rpt.pt_<Тип>_<Таблиця>`), реєстр (`rpt.reg_<Код>`), інша таблиця того самого
 * шаблону (її стабільна вʼюха; рядки зіставляються в межах документа й періоду). Ключ — «колонка рядка
 * або шапки документа = колонка приєднаної вʼюхи». Шапка документа приєднана завжди, її описувати не треба.
 *
 * Кратність («скільки рядків без пари і скільки розмножиться») сервер лічить на ЗБЕРЕЖЕНІЙ чернетці, тому з
 * незбереженими правками кнопка вимкнена.
 *
 * ⚠ Код типу дозволу, таблиці й реєстру вводиться текстом (переліку цілей сервер ще не віддає); рядок під полями одразу
 * каже, чи є така вʼюха і скільки в неї колонок.
 */
export function JoinsModal({
  datasetId,
  spec,
  ordinal,
  sourceColumns,
  permitKeys,
  canCheck,
  readOnly,
  opened,
  onClose,
  onChange,
}: {
  readonly datasetId: number;
  readonly spec: DatasetSpec;
  readonly ordinal: number;
  readonly sourceColumns: readonly DatasetSourceColumn[] | undefined;
  /** Кандидати ключа дозволу з опису джерела; перший — той, що бере застосунок. */
  readonly permitKeys?: readonly PermitKeyCandidate[] | null | undefined;
  /** Є збережена чернетка без незбережених правок — кратність лічиться саме на ній. */
  readonly canCheck: boolean;
  readonly readOnly: boolean;
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly onChange: (next: DatasetSpec) => void;
}): JSX.Element {
  const joins = joinsOf(spec, ordinal);
  const templateCode = spec.sources[ordinal - 1]?.templateCode ?? '';
  const calc = spec.sources[ordinal - 1]?.shape === 'CalcSubject';

  return (
    <Modal opened={opened} onClose={onClose} title={t('reportDatasets.joins.title', { source: sourceTitle(spec, ordinal) })} size="xl">
      <Stack gap="sm">
        <Text size="sm" c="dimmed">
          {t('reportDatasets.joins.lead')}
        </Text>
        {joins.length === 0 && <Text size="sm">{t('reportDatasets.joins.none')}</Text>}
        {joins.map((join, index) => (
          <JoinCard
            key={index}
            datasetId={datasetId}
            ordinal={ordinal}
            index={index}
            join={join}
            duplicateAlias={joins.some((other, at) => at !== index && other.alias.toLowerCase() === join.alias.toLowerCase())}
            usage={joinUsage(spec, ordinal, join.alias)}
            templateCode={templateCode}
            sourceColumns={sourceColumns}
            permitKeys={permitKeys}
            allowAsOf={spec.sources[ordinal - 1]?.shape !== 'PermitFact' && !calc}
            calc={calc}
            canCheck={canCheck}
            readOnly={readOnly}
            onUpdate={(patch) => onChange(updateJoin(spec, ordinal, index, patch))}
            onRemove={() => onChange(removeJoin(spec, ordinal, index))}
          />
        ))}
        <Group justify="space-between">
          {!readOnly ? (
            <Button
              size="xs"
              variant="default"
              disabled={joins.length >= MAX_JOINS_PER_SOURCE}
              onClick={() =>
                onChange(
                  addJoin(spec, ordinal, {
                    alias: nextJoinAlias(joins),
                    kind: 'PermitHeader',
                    target: {},
                    keys: calc ? calcPermitJoinKeys('PermitHeader') : permitJoinKeys('PermitHeader', permitKeys, HEADER_JOIN_ALIAS),
                  }),
                )
              }
            >
              {t('reportDatasets.joins.add')}
            </Button>
          ) : (
            <span />
          )}
          <Button onClick={onClose}>{t('reportDatasets.joins.close')}</Button>
        </Group>
      </Stack>
    </Modal>
  );
}
