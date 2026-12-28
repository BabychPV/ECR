import { Suspense, useMemo, useState, type JSX } from 'react';
import {
  Badge,
  Group,
  Paper,
  Select,
  SimpleGrid,
  Skeleton,
  Stack,
  Table,
  Text,
  Title,
  UnstyledButton,
} from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import type { ComboboxItem, OptionsFilter } from '@mantine/core';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, TemplateStructureDto } from '@/api/types';
import type { RegistryMissingPolicy } from '@/features/sources/registrySyncPolicyApi';
import { templatesListQuery, templateVersionsQuery } from '@/features/templates/templateQueries';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { can, useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { listStreams } from '../streamReads';
import { lazyPart } from '@/shared/ui/lazyPart';

/*
 * ✎ integ-pi-wizard-inline-create: the "+ New …" forms are separate chunks, loaded only on click (route budget
 * ExternalCalculationsPage, D-132: the wizard is reachable from there too, via "Add input from PI").
 */
const NewStreamInline = lazyPart(async () => ({ default: (await import('./NewStreamInline')).NewStreamInline }));
const NewRegistryInline = lazyPart(async () => ({ default: (await import('./NewRegistryInline')).NewRegistryInline }));
import { columnWithRole, hasRole, roleLabel, type Destination, type WizardColumn } from './wizardModel';

/** Cell target for one Value column (variant C). */
export interface CellTarget {
  readonly rowKey: string | null;
  readonly columnDefId: number | null;
  readonly aggregation: 'Sum' | 'Avg';
}

/** Step 3 choice. */
export interface DestinationState {
  readonly kind: Destination;
  /** A: external calculation stream. */
  readonly calcSubjectId: number | null;
  /** B: reference, the reference field for each column (by column name), disappearance policy. */
  readonly registryDefId: number | null;
  readonly registryFields: Readonly<Record<string, number | null>>;
  readonly missingPolicy: RegistryMissingPolicy;
  /** C: template, version, table, target of each Value column. */
  readonly templateId: number | null;
  readonly versionId: number | null;
  readonly tableId: number | null;
  readonly cellTargets: Readonly<Record<string, CellTarget>>;
}

export const EmptyDestination: DestinationState = {
  kind: 'Calc',
  calcSubjectId: null,
  registryDefId: null,
  registryFields: {},
  missingPolicy: 'MarkOrphaned',
  templateId: null,
  versionId: null,
  tableId: null,
  cellTargets: {},
};

/** Whether the step 3 choice is complete. */
export function destinationReady(state: DestinationState, columns: readonly WizardColumn[]): boolean {
  switch (state.kind) {
    case 'Calc':
      return state.calcSubjectId !== null;
    case 'Registry':
      return state.registryDefId !== null;
    case 'Cells':
      return (
        state.tableId !== null &&
        valueColumns(columns).some((column) => {
          const target = state.cellTargets[column.name];

          return target !== undefined && target.rowKey !== null && target.columnDefId !== null;
        })
      );
  }
}

/**
 * ✎ integ-pi-wizard-inline-create: "+ New stream" / "+ New registry" — an item in the choice field that opens the form right here, on
 * step 3. The item stays in the list for any search.
 */
const NewOption = '__new__';

const keepNewOption: OptionsFilter = ({ options, search }) => {
  const text = search.trim().toLowerCase();

  return (options as ComboboxItem[]).filter(
    (option) => option.value === NewOption || text.length === 0 || option.label.toLowerCase().includes(text),
  );
};

/** What the wizard gives step 3 for inline creation (without it there are no "+ New …" items). */
export interface InlineCreate {
  /** Code and name from step 1 — a hint for the code and name of a new stream or reference. */
  readonly suggestedCode: string;
  readonly suggestedName: string;
  /** Creates a collection entity with the step 2 columns (a new stream needs an input entity). */
  readonly ensureEntity: () => Promise<number>;
}

/** Columns with the Value role — they go into the cells. */
export function valueColumns(columns: readonly WizardColumn[]): WizardColumn[] {
  return columns.filter((column) => column.selected && hasRole(column, 'Value'));
}

/**
 * Step 3 "Where to write" (screen 4): three clear variants instead of "Event mappings" / "bind a registry first". A click on the
 * card changes the settings block under it.
 */
export function StepDestination({
  dataSourceCode,
  columns,
  state,
  onState,
  lockedStream,
  canLinkStream,
  inline,
}: {
  readonly dataSourceCode: string;
  readonly columns: readonly WizardColumn[];
  readonly state: DestinationState;
  readonly onState: (state: DestinationState) => void;
  /** "Add input from PI" from the stream page: variant A with this stream, the others unavailable. */
  readonly lockedStream: number | null;
  /** A stream input is a stream write (SRC-4): `Integration.Manage` and `Calculation.ManageSourceBinding`; without them A is unavailable. */
  readonly canLinkStream: boolean;
  /** ✎ integ-pi-wizard-inline-create: "+ New stream" and "+ New registry" right here; without it — only choosing an existing one. */
  readonly inline?: InlineCreate | undefined;
}): JSX.Element {
  const cards: readonly { kind: Destination; title: string; hint: string }[] = [
    { kind: 'Calc', title: t('piWizard.destCalc'), hint: t('piWizard.destCalcHint') },
    { kind: 'Registry', title: t('piWizard.destRegistry'), hint: t('piWizard.destRegistryHint') },
    { kind: 'Cells', title: t('piWizard.destCells'), hint: t('piWizard.destCellsHint') },
  ];

  return (
    <Stack gap="sm" data-wizard-destination={state.kind}>
      <SimpleGrid cols={3} spacing="md">
        {cards.map((card) => {
          const on = state.kind === card.kind;
          const noRight = card.kind === 'Calc' && !canLinkStream;
          const disabled = (lockedStream !== null && card.kind !== 'Calc') || noRight;

          return (
            <UnstyledButton
              key={card.kind}
              disabled={disabled}
              onClick={() => onState({ ...state, kind: card.kind })}
              aria-pressed={on}
              data-wizard-dest-card={card.kind}
              p="sm"
              bg="var(--mantine-color-default-hover)"
              opacity={disabled ? 0.6 : 1}
              style={{
                borderRadius: 'var(--mantine-radius-md)',
                border: on
                  ? '2px solid var(--mantine-primary-color-filled)'
                  : '1px solid var(--mantine-color-default-border)',
              }}
            >
              <Text fw={500} size="sm">
                {card.title}
              </Text>
              <Text size="xs" c="dimmed">
                {card.hint}
              </Text>
              {noRight && (
                <Text size="xs" c="statusWarning" mt="xs" data-wizard-dest-no-right="">
                  {t('piWizard.noStreamRight')}
                </Text>
              )}
            </UnstyledButton>
          );
        })}
      </SimpleGrid>

      <Paper
        p="md"
        radius="md"
        style={{ border: '2px solid var(--mantine-primary-color-filled)' }}
        data-wizard-dest-block={state.kind}
      >
        {state.kind === 'Calc' && (
          <CalcBlock
            dataSourceCode={dataSourceCode}
            columns={columns}
            state={state}
            onState={onState}
            locked={lockedStream !== null}
            inline={inline}
          />
        )}
        {state.kind === 'Registry' && <RegistryBlock columns={columns} state={state} onState={onState} inline={inline} />}
        {state.kind === 'Cells' && <CellsBlock columns={columns} state={state} onState={onState} />}
      </Paper>
    </Stack>
  );
}

function CalcBlock({
  dataSourceCode,
  columns,
  state,
  onState,
  locked,
  inline,
}: {
  readonly dataSourceCode: string;
  readonly columns: readonly WizardColumn[];
  readonly state: DestinationState;
  readonly onState: (state: DestinationState) => void;
  readonly locked: boolean;
  readonly inline: InlineCreate | undefined;
}): JSX.Element {
  const list = useQuery({ queryKey: queryKeys.calcSubjects.list(), queryFn: listStreams });
  const [creating, setCreating] = useState(false);
  const canCreate = inline !== undefined && !locked;
  const start = columnWithRole(columns, 'Start');
  const options = useMemo(
    () =>
      (list.data?.items ?? [])
        .filter((subject) => subject.dataSourceCode === dataSourceCode || subject.id === state.calcSubjectId)
        .map((subject) => ({
          value: String(subject.id),
          label: subject.methodologyCode.length > 0 ? `${subject.code} — ${subject.name} (${subject.methodologyCode})` : `${subject.code} — ${subject.name}`,
        }))
        .concat(canCreate ? [{ value: NewOption, label: t('piWizard.newStream') }] : []),
    [list.data, dataSourceCode, state.calcSubjectId, canCreate],
  );
  const chosen = columns.filter((column) => column.selected);
  const dimensions = chosen.filter((column) => hasRole(column, 'Dimension'));

  return (
    <Stack gap="sm">
      <Title order={3} size="h5" fw={500}>
        {t('piWizard.destCalcTitle')}
      </Title>
      {list.isError && <ErrorAlert error={list.error} onRetry={() => void list.refetch()} />}
      <Group gap="md" align="flex-end">
        <Select
          size="xs"
          miw={420}
          label={t('piWizard.stream')}
          placeholder={t('piWizard.streamPick')}
          data={options}
          value={state.calcSubjectId === null ? null : String(state.calcSubjectId)}
          onChange={(value) => {
            if (value === NewOption) setCreating(true);
            else onState({ ...state, calcSubjectId: value === null ? null : Number(value) });
          }}
          disabled={locked || list.isPending}
          nothingFoundMessage={t('piWizard.streamNone')}
          searchable
          filter={keepNewOption}
          data-wizard-stream=""
        />
        {start !== null && (
          <Badge variant="outline" color="gray" tt="none" size="lg" data-wizard-month-by="">
            {t('piWizard.monthBy', { column: start.ecrName })}
          </Badge>
        )}
      </Group>
      {creating && inline !== undefined && (
        <Suspense fallback={<Skeleton h={120} data-wizard-inline-loading="" />}>
          <NewStreamInline
            suggestedCode={inline.suggestedCode}
            suggestedName={inline.suggestedName}
            ensureEntity={inline.ensureEntity}
            onCreated={(calcSubjectId) => {
              setCreating(false);
              onState({ ...state, calcSubjectId });
            }}
            onCancel={() => setCreating(false)}
          />
        </Suspense>
      )}
      <Table verticalSpacing={6} data-wizard-calc-map="">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('piWizard.colEcrNameFromStep2')}</Table.Th>
            <Table.Th>{t('piWizard.colRole')}</Table.Th>
            <Table.Th>{t('piWizard.colStreamInput')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {chosen.map((column) => (
            <Table.Tr key={column.name}>
              <Table.Td>
                <Text size="sm">{column.ecrName}</Text>
              </Table.Td>
              <Table.Td>
                <Text size="sm" c="dimmed">
                  {roleLabel(column.role)}
                </Text>
              </Table.Td>
              <Table.Td>
                <Text size="sm" c={hasRole(column, 'Text') ? 'dimmed' : 'inherit'}>
                  {streamInputText(column)}
                </Text>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {dimensions.length > 0 && (
        <Stack gap="xs">
          <Title order={4} size="h6" fw={500}>
            {t('piWizard.dictMatching')}
          </Title>
          <Text size="xs" c="dimmed">
            {t('piWizard.dictMatchingHint', { columns: dimensions.map((column) => column.ecrName).join(', ') })}
          </Text>
        </Stack>
      )}
    </Stack>
  );
}

function streamInputText(column: WizardColumn): string {
  switch (column.role) {
    case 'Key':
      return t('piWizard.streamKey');
    case 'Start':
      return t('piWizard.streamStart');
    case 'End':
      return t('piWizard.streamEnd');
    case 'ChangedAt':
      return t('piWizard.streamChangedAt');
    case 'Dimension':
      return t('piWizard.streamDimension');
    case 'Value':
      return t('piWizard.streamValue');
    case 'Text':
      return t('piWizard.streamText');
  }
}

function RegistryBlock({
  columns,
  state,
  onState,
  inline,
}: {
  readonly columns: readonly WizardColumn[];
  readonly state: DestinationState;
  readonly onState: (state: DestinationState) => void;
  readonly inline: InlineCreate | undefined;
}): JSX.Element {
  const session = useSession();
  // The same rights as in the registry constructor: create a container and publish the description at once.
  const canCreate = inline !== undefined && can(session.data, 'Registry.EditDefinition') && can(session.data, 'Registry.Publish');
  const [creating, setCreating] = useState(false);
  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
  });
  const registry = registries.data?.find((candidate) => candidate.id === state.registryDefId);
  const key = columnWithRole(columns, 'Key');
  const fieldOptions = useMemo(
    () => [
      { value: '', label: t('piWizard.fieldNone') },
      ...(registry?.fields ?? []).filter((field) => field.isRetired !== true).map((field) => {
        const name = localized(field.nameL10n);

        return { value: String(field.id), label: name.length > 0 ? `${name} (${field.code})` : field.code };
      }),
    ],
    [registry],
  );

  return (
    <Stack gap="sm">
      <Title order={3} size="h5" fw={500}>
        {t('piWizard.destRegistryTitle')}
      </Title>
      {registries.isError && <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />}
      <Group gap="md" align="flex-end">
        <Select
          size="xs"
          miw={320}
          label={t('piWizard.registry')}
          placeholder={t('piWizard.registryPick')}
          searchable
          data={(registries.data ?? [])
            .map((candidate) => {
              const name = localized(candidate.nameL10n);

              return { value: String(candidate.id), label: name.length > 0 ? name : candidate.code };
            })
            .concat(canCreate ? [{ value: NewOption, label: t('piWizard.newRegistry') }] : [])}
          value={state.registryDefId === null ? null : String(state.registryDefId)}
          onChange={(value) => {
            if (value === NewOption) setCreating(true);
            else onState({ ...state, registryDefId: value === null ? null : Number(value), registryFields: {} });
          }}
          disabled={registries.isPending}
          filter={keepNewOption}
          data-wizard-registry=""
        />
        <Text size="sm" c="dimmed" pb="xs">
          {t('piWizard.matchBy', { column: key?.ecrName ?? '—' })}
        </Text>
      </Group>
      {creating && inline !== undefined && (
        <Suspense fallback={<Skeleton h={160} data-wizard-inline-loading="" />}>
          <NewRegistryInline
            columns={columns}
            suggestedCode={inline.suggestedCode}
            suggestedName={inline.suggestedName}
            onCreated={(registryDefId, registryFields) => {
              setCreating(false);
              onState({ ...state, registryDefId, registryFields });
            }}
            onCancel={() => setCreating(false)}
          />
        </Suspense>
      )}
      {registry !== undefined && (
        <Table verticalSpacing={6} data-wizard-registry-map="">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('piWizard.colPiAttribute')}</Table.Th>
              <Table.Th w={320}>{t('piWizard.colRegistryField')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {columns
              // The Key column is matched by sync by the external key; shown only with a field (the key field of a new registry).
              .filter((column) => column.selected && (column.role !== 'Key' || (state.registryFields[column.name] ?? null) !== null))
              .map((column) => (
                <Table.Tr key={column.name}>
                  <Table.Td>
                    <Text size="sm">{column.ecrName}</Text>
                  </Table.Td>
                  <Table.Td>
                    <Select
                      size="xs"
                      aria-label={t('piWizard.fieldFor', { column: column.ecrName })}
                      data={fieldOptions}
                      allowDeselect={false}
                      value={String(state.registryFields[column.name] ?? '')}
                      onChange={(value) =>
                        onState({
                          ...state,
                          registryFields: { ...state.registryFields, [column.name]: value === null || value === '' ? null : Number(value) },
                        })
                      }
                    />
                  </Table.Td>
                </Table.Tr>
              ))}
          </Table.Tbody>
        </Table>
      )}
      <Group gap="xs">
        <Text size="sm" c="dimmed">
          {t('piWizard.missingPolicy')}
        </Text>
        <Select
          size="xs"
          miw={320}
          aria-label={t('piWizard.missingPolicy')}
          allowDeselect={false}
          data={[
            { value: 'MarkOrphaned', label: t('piWizard.missingMark') },
            { value: 'Deactivate', label: t('piWizard.missingDeactivate') },
            { value: 'Ignore', label: t('piWizard.missingIgnore') },
          ]}
          value={state.missingPolicy}
          onChange={(value) => onState({ ...state, missingPolicy: (value ?? 'MarkOrphaned') as RegistryMissingPolicy })}
          data-wizard-missing-policy=""
        />
      </Group>
    </Stack>
  );
}

function CellsBlock({
  columns,
  state,
  onState,
}: {
  readonly columns: readonly WizardColumn[];
  readonly state: DestinationState;
  readonly onState: (state: DestinationState) => void;
}): JSX.Element {
  const templates = useQuery(templatesListQuery);
  const versions = useQuery({ ...templateVersionsQuery(state.templateId ?? undefined), enabled: state.templateId !== null });
  const versionId = useMemo(() => {
    const items = versions.data?.items ?? [];
    const published = items.filter((version) => version.status === 'Published');
    const latest = (published.length > 0 ? published : items).reduce<number | null>(
      (best, version) => (best === null || version.id > best ? version.id : best),
      null,
    );

    return latest;
  }, [versions.data]);
  const structure = useQuery({
    queryKey: queryKeys.templates.version(versionId ?? 0),
    queryFn: () => apiFetch<TemplateStructureDto>(`/api/v1/template-versions/${String(versionId)}/structure`),
    enabled: versionId !== null,
  });
  const tables = useMemo(
    () =>
      (structure.data?.sheets ?? []).flatMap((sheet) =>
        sheet.tables.map((table) => ({ sheet, table, label: `${localized(sheet.nameL10n) || sheet.code} · ${localized(table.nameL10n) || table.code}` })),
      ),
    [structure.data],
  );
  const table = tables.find((candidate) => candidate.table.id === state.tableId)?.table;
  const values = valueColumns(columns);

  return (
    <Stack gap="sm">
      <Title order={3} size="h5" fw={500}>
        {t('piWizard.destCellsTitle')}
      </Title>
      {templates.isError && <ErrorAlert error={templates.error} onRetry={() => void templates.refetch()} />}
      {structure.isError && <ErrorAlert error={structure.error} onRetry={() => void structure.refetch()} />}
      <Group gap="md">
        <Select
          size="xs"
          miw={260}
          label={t('piWizard.template')}
          searchable
          data={(templates.data?.items ?? [])
            .filter((template) => !template.isArchived)
            .map((template) => ({ value: String(template.id), label: template.code }))}
          value={state.templateId === null ? null : String(state.templateId)}
          onChange={(value) =>
            onState({ ...state, templateId: value === null ? null : Number(value), versionId: null, tableId: null, cellTargets: {} })
          }
          data-wizard-template=""
        />
        <Select
          size="xs"
          miw={360}
          label={t('piWizard.sheet')}
          searchable
          disabled={structure.data === undefined}
          data={tables.map((candidate) => ({ value: String(candidate.table.id), label: candidate.label }))}
          value={state.tableId === null ? null : String(state.tableId)}
          onChange={(value) =>
            onState({ ...state, versionId, tableId: value === null ? null : Number(value), cellTargets: {} })
          }
          data-wizard-sheet=""
        />
      </Group>
      {versions.isFetching || structure.isFetching ? <Skeleton h={60} /> : null}
      {values.length === 0 ? (
        <Text size="sm" c="dimmed" data-wizard-cells-novalue="">
          {t('piWizard.cellsNeedValue')}
        </Text>
      ) : table !== undefined ? (
        <Table verticalSpacing={6} data-wizard-cells-map="">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('piWizard.colPiAttribute')}</Table.Th>
              <Table.Th w={260}>{t('piWizard.colRow')}</Table.Th>
              <Table.Th w={220}>{t('piWizard.colColumn')}</Table.Th>
              <Table.Th w={160}>{t('piWizard.colMonthValue')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {values.map((column) => {
              const target = state.cellTargets[column.name] ?? { rowKey: null, columnDefId: null, aggregation: 'Sum' };
              const set = (patch: Partial<CellTarget>): void =>
                onState({ ...state, cellTargets: { ...state.cellTargets, [column.name]: { ...target, ...patch } } });

              return (
                <Table.Tr key={column.name}>
                  <Table.Td>
                    <Text size="sm">{column.ecrName}</Text>
                  </Table.Td>
                  <Table.Td>
                    <Select
                      size="xs"
                      searchable
                      aria-label={t('piWizard.colRow')}
                      data={table.rows.map((row) => ({ value: row.rowKey, label: row.label ?? row.rowKey }))}
                      value={target.rowKey}
                      onChange={(value) => set({ rowKey: value })}
                    />
                  </Table.Td>
                  <Table.Td>
                    <Select
                      size="xs"
                      searchable
                      aria-label={t('piWizard.colColumn')}
                      data={table.columns
                        .filter((candidate) => !candidate.isHidden)
                        .map((candidate) => ({ value: String(candidate.id), label: localized(candidate.headerL10n) || candidate.code }))}
                      value={target.columnDefId === null ? null : String(target.columnDefId)}
                      onChange={(value) => set({ columnDefId: value === null ? null : Number(value) })}
                    />
                  </Table.Td>
                  <Table.Td>
                    <Select
                      size="xs"
                      aria-label={t('piWizard.colMonthValue')}
                      allowDeselect={false}
                      data={[
                        { value: 'Sum', label: t('piWizard.aggSum') },
                        { value: 'Avg', label: t('piWizard.aggAvg') },
                      ]}
                      value={target.aggregation}
                      onChange={(value) => set({ aggregation: value === 'Avg' ? 'Avg' : 'Sum' })}
                    />
                  </Table.Td>
                </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
      ) : null}
    </Stack>
  );
}
