import { useEffect, useState, type JSX } from 'react';
import {
  Badge,
  Box,
  Button,
  Group,
  Loader,
  Paper,
  Radio,
  ScrollArea,
  SimpleGrid,
  Skeleton,
  Stack,
  Table,
  Text,
  TextInput,
  Textarea,
  Title,
  UnstyledButton,
} from '@mantine/core';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import type { SourceEntityStatus } from '@/api/types';
import {
  catalogKind,
  catalogKindHint,
  catalogLabel,
  fetchSourceCatalog,
  isTruncatedMarker,
  type CatalogKind,
  type SourceCatalogItem,
} from '@/features/mapping/piafCatalogApi';
import { t } from '@/shared/i18n';
import { SourceReadError } from './SourceReadError';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { PreviewTable } from './PreviewTable';
import { KindBadge } from './KindBadge';
import { AfTree, ChosenBar } from './AfTree';
import { TemplateValues } from './TemplateValues';
import { entityKindOf, methodOf, type PickedFocus, type PickedObject } from './wizardModel';
import {
  eventTemplatesQuery,
  latestEventsQuery,
  previewQuery,
  sqlPreviewRequest,
  viewColumnsQuery,
  viewPreviewRequest,
} from './wizardQueries';
import { keptRead } from '@/shared/ui/keptRead';

/** Switch above the tree: which way to take data (layout 11.12: "three ways"). */
type Way = 'Template' | 'View' | 'Sql';

/** Tree groups for the way. */
const Groups: Record<Exclude<Way, 'Sql'>, readonly CatalogKind[]> = {
  View: ['TemplateView'],
  Template: ['EventTemplate', 'ElementTemplate'],
};

/**
 * Step 1 "Template" (screen 2): the RTQP/AF catalog tree on the left, on the right — what it is, how much data and 5 live rows.
 * The main way is RTQP views (human decision 11.12), so the switch starts with it.
 */
export function StepSource({
  dataSourceId,
  existing,
  picked,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly existing: readonly SourceEntityStatus[];
  readonly picked: PickedObject | null;
  readonly onPick: (picked: PickedObject | null) => void;
}): JSX.Element {
  const [way, setWay] = useState<Way>(picked?.method === 'Sql' ? 'Sql' : picked?.method === 'Template' ? 'Template' : 'View');
  const [search, setSearch] = useState('');
  const debouncedTerm = useDebouncedFilter(search.trim());

  return (
    <SimpleGrid cols={{ base: 1, md: 2 }} spacing="md" style={{ gridTemplateColumns: 'minmax(260px, 320px) minmax(0, 1fr)' }}>
      <Paper withBorder p="sm" radius="md" data-wizard-tree="">
        <Stack gap="xs">
          <Radio.Group
            value={way}
            onChange={(value) => {
              setWay(value as Way);
              onPick(null);
            }}
            aria-label={t('piWizard.way')}
          >
            <Group gap="sm">
              <Radio size="xs" value="Template" label={t('piWizard.wayTemplates')} data-wizard-way="Template" />
              <Radio size="xs" value="View" label={t('piWizard.wayViews')} data-wizard-way="View" />
              <Radio size="xs" value="Sql" label={t('piWizard.waySql')} data-wizard-way="Sql" />
            </Group>
          </Radio.Group>
          {way !== 'Sql' && (
            <>
              <TextInput
                size="xs"
                aria-label={t('piWizard.search')}
                placeholder={t('piWizard.search')}
                value={search}
                onChange={(event) => setSearch(event.currentTarget.value)}
                data-wizard-search=""
              />
              {way === 'Template' && <ChosenBar dataSourceId={dataSourceId} picked={picked} onClear={() => onPick(null)} />}
              <ScrollArea.Autosize mah="var(--pi-wizard-pane-h, 52vh)" type="auto" offsetScrollbars>
                <CatalogTree
                  dataSourceId={dataSourceId}
                  debouncedTerm={debouncedTerm}
                  kinds={Groups[way]}
                  chosen={picked}
                  onChoose={(item, focus) => {
                    const kind = entityKindOf(catalogKind(item));
                    if (kind === null) return;
                    onPick({
                      method: methodOf(kind),
                      kind,
                      code: item.code,
                      displayName: item.displayName,
                      path: item.path,
                      sql: null,
                      focus,
                    });
                  }}
                />
              </ScrollArea.Autosize>
            </>
          )}
          {way === 'Sql' && (
            <Text size="xs" c="dimmed">
              {t('piWizard.sqlHint')}
            </Text>
          )}
        </Stack>
      </Paper>

      <Paper withBorder p="sm" radius="md" data-wizard-detail="">
        {way === 'Sql' ? (
          <SqlPane dataSourceId={dataSourceId} picked={picked?.method === 'Sql' ? picked : null} onPick={onPick} />
        ) : picked === null || picked.method === 'Sql' ? (
          <Text size="sm" c="dimmed" data-wizard-detail-empty="">
            {t('piWizard.pickHint')}
          </Text>
        ) : (
          <ObjectDetail dataSourceId={dataSourceId} picked={picked} existing={existing} />
        )}
      </Paper>
    </SimpleGrid>
  );
}

/** Catalog root tree: group headings, as in PI SQL Commander (Master › Category › Views). */
function CatalogTree({
  dataSourceId,
  debouncedTerm,
  kinds,
  chosen,
  onChoose,
}: {
  readonly dataSourceId: number;
  readonly debouncedTerm: string;
  readonly kinds: readonly CatalogKind[];
  readonly chosen: PickedObject | null;
  readonly onChoose: (item: SourceCatalogItem, focus?: PickedFocus) => void;
}): JSX.Element {
  const catalog = useInfiniteQuery({
    queryKey: ['piaf-catalog', dataSourceId, 'wizard-root', debouncedTerm] as const,
    queryFn: ({ pageParam }) => fetchSourceCatalog(dataSourceId, { path: null, search: debouncedTerm, cursor: pageParam }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.nextCursor,
    retry: false,
  });

  const { lost, notice } = keptRead(catalog);
  if (lost !== null) return <SourceReadError error={catalog.error} onRetry={() => void catalog.refetch()} />;
  if (catalog.data === undefined) {
    return (
      <Stack gap="xs" data-wizard-tree-loading="">
        {[0, 1, 2, 3, 4].map((n) => (
          <Skeleton key={n} h={22} />
        ))}
      </Stack>
    );
  }

  const items = catalog.data.pages.flatMap((page) => page.items).filter((item) => !isTruncatedMarker(item));
  const more = catalog.hasNextPage && (
    <Button size="xs" variant="subtle" loading={catalog.isFetchingNextPage} onClick={() => void catalog.fetchNextPage()}>
      {t('sources.catalogMore')}
    </Button>
  );

  // ✎ all1217-pi-data-flow: templates — as an AF tree (template → attributes and elements → element attributes).
  if (kinds.includes('ElementTemplate')) {
    return (
      <Stack gap="xs">
        {notice}
        <AfTree
          dataSourceId={dataSourceId}
          rootItems={items}
          chosen={chosen}
          onPick={(pick) => onChoose(pick.template, pick.focus)}
        />
        {more}
      </Stack>
    );
  }

  return (
    <Stack gap="xs">
      {notice}
      {kinds.map((kind) => {
        const own = items.filter((item) => catalogKind(item) === kind);

        return (
          <Box key={kind} data-wizard-group={kind}>
            <Text size="xs" c="dimmed" tt="uppercase" mt="xs" mb="xs" fw={500} title={catalogKindHint(kind)}>
              {groupTitle(kind)}
            </Text>
            {own.length === 0 ? (
              <Text size="xs" c="dimmed" px="xs" data-wizard-group-empty={kind}>
                {t('piWizard.groupEmpty')}
              </Text>
            ) : (
              own.map((item) => {
                const selected = chosen !== null && chosen.code === item.code && chosen.method !== 'Sql';

                return (
                  <UnstyledButton
                    key={`${kind}:${item.code}`}
                    onClick={() => onChoose(item)}
                    px="xs"
                    py="xs"
                    w="100%"
                    bg={selected ? 'var(--mantine-primary-color-light)' : 'transparent'}
                    style={{ borderRadius: 'var(--mantine-radius-sm)' }}
                    aria-pressed={selected}
                    data-wizard-item={item.code}
                    data-wizard-selected={selected ? 'true' : undefined}
                  >
                    <Text size="sm" truncate="end" title={catalogLabel(item)} fw={selected ? 600 : undefined}>
                      {item.code}
                    </Text>
                  </UnstyledButton>
                );
              })
            )}
          </Box>
        );
      })}
      {catalog.hasNextPage && (
        <Button size="xs" variant="subtle" loading={catalog.isFetchingNextPage} onClick={() => void catalog.fetchNextPage()}>
          {t('sources.catalogMore')}
        </Button>
      )}
    </Stack>
  );
}

function groupTitle(kind: CatalogKind): string {
  switch (kind) {
    case 'TemplateView':
      return t('piWizard.groupViews');
    case 'EventTemplate':
      return t('piWizard.groupEventTemplates');
    case 'ElementTemplate':
      return t('piWizard.groupElementTemplates');
    default:
      return kind;
  }
}

/** Right part: "what it is", how much data, whether it is already used, and live rows. */
function ObjectDetail({
  dataSourceId,
  picked,
  existing,
}: {
  readonly dataSourceId: number;
  readonly picked: PickedObject;
  readonly existing: readonly SourceEntityStatus[];
}): JSX.Element {
  const used = existing.find((entity) => entity.code === picked.code);

  return (
    <Stack gap="sm" data-wizard-object={picked.code}>
      <Group gap="xs" wrap="nowrap">
        <KindBadge kind={picked.kind} />
        <Title order={3} size="h4" fw={500}>
          {picked.code}
        </Title>
      </Group>
      <Table variant="vertical" withRowBorders={false} verticalSpacing={4} layout="fixed">
        <Table.Tbody>
          <Table.Tr>
            <Table.Th w={160} bg="transparent">
              <Text size="sm" c="dimmed">
                {t('piWizard.whatItIs')}
              </Text>
            </Table.Th>
            <Table.Td>
              <Text size="sm">
                {picked.displayName !== null && picked.displayName !== picked.code ? `${picked.displayName} · ` : ''}
                {catalogKindHint(picked.kind)}
              </Text>
            </Table.Td>
          </Table.Tr>
          <CountRow dataSourceId={dataSourceId} picked={picked} />
          <Table.Tr>
            <Table.Th bg="transparent">
              <Text size="sm" c="dimmed">
                {t('piWizard.alreadyUsed')}
              </Text>
            </Table.Th>
            <Table.Td>
              <Text size="sm" c={used === undefined ? 'dimmed' : 'inherit'} data-wizard-used={used === undefined ? 'no' : 'yes'}>
                {used === undefined ? t('piWizard.notUsedYet') : t('piWizard.usedAlready', { name: used.displayName ?? used.code })}
              </Text>
            </Table.Td>
          </Table.Tr>
        </Table.Tbody>
      </Table>
      {picked.kind === 'TemplateView' && <ViewRows dataSourceId={dataSourceId} view={picked.code} />}
      {picked.kind === 'EventTemplate' && <EventRows dataSourceId={dataSourceId} template={picked.code} />}
      {picked.kind === 'ElementTemplate' && <TemplateValues dataSourceId={dataSourceId} picked={picked} />}
    </Stack>
  );
}

/** The line "Columns / Attributes: N (the next step — choose the needed ones)". */
function CountRow({ dataSourceId, picked }: { readonly dataSourceId: number; readonly picked: PickedObject }): JSX.Element {
  const columns = useQuery({ ...viewColumnsQuery(dataSourceId, picked.code), enabled: picked.kind === 'TemplateView' });
  const templates = useQuery({ ...eventTemplatesQuery(dataSourceId), enabled: picked.kind === 'EventTemplate' });

  const count =
    picked.kind === 'TemplateView'
      ? columns.data?.filter((column) => !column.isParameter).length
      : picked.kind === 'EventTemplate'
        ? templates.data?.find((template) => template.templateName === picked.code)?.attributes.length
        : undefined;

  if (picked.kind === 'ElementTemplate') return <></>;

  return (
    <Table.Tr>
      <Table.Th bg="transparent">
        <Text size="sm" c="dimmed">
          {picked.kind === 'TemplateView' ? t('piWizard.columnsCount') : t('piWizard.attributesCount')}
        </Text>
      </Table.Th>
      <Table.Td>
        {count === undefined ? (
          columns.isError || templates.isError ? (
            <Text size="sm" c="dimmed">
              —
            </Text>
          ) : (
            <Loader size="xs" />
          )
        ) : (
          <Text size="sm" data-wizard-count={count}>
            {t('piWizard.countNextStep', { count })}
          </Text>
        )}
      </Table.Td>
    </Table.Tr>
  );
}

/** "5 latest rows from PI" for a view. */
function ViewRows({ dataSourceId, view }: { readonly dataSourceId: number; readonly view: string }): JSX.Element {
  const preview = useQuery(previewQuery(dataSourceId, viewPreviewRequest(view)));

  return (
    <Stack gap="xs">
      <Title order={4} size="h5" fw={500}>
        {t('piWizard.latestRows')}
      </Title>
      {preview.isError ? (
        <SourceReadError error={preview.error} onRetry={() => void preview.refetch()} />
      ) : preview.isPending ? (
        <Skeleton h={120} data-wizard-preview-loading="" />
      ) : (
        <>
          <PreviewTable
            testId="source"
            columns={preview.data.columns.map((column) => column.name)}
            rows={preview.data.rows}
          />
          <Text size="xs" c="dimmed" data-wizard-preview-meta="">
            {t('piWizard.previewMeta', {
              rows: preview.data.rows.length,
              seconds: (preview.data.elapsedMs / 1000).toFixed(1),
              columns: preview.data.columns.length,
            })}
          </Text>
        </>
      )}
    </Stack>
  );
}

/** "5 latest events from PI" for an event template. */
function EventRows({ dataSourceId, template }: { readonly dataSourceId: number; readonly template: string }): JSX.Element {
  const events = useQuery(latestEventsQuery(dataSourceId, template));
  const { lost, notice } = keptRead(events);

  return (
    <Stack gap="xs">
      <Title order={4} size="h5" fw={500}>
        {t('piWizard.latestEvents')}
      </Title>
      {notice}
      {lost !== null ? (
        <SourceReadError error={events.error} onRetry={() => void events.refetch()} />
      ) : events.data === undefined ? (
        <Skeleton h={120} />
      ) : (
        <PreviewTable
          testId="source"
          columns={[t('piWizard.colName'), t('piWizard.colStart'), t('piWizard.colEnd'), t('piWizard.colElement')]}
          rows={events.data.events.map((event) => [event.name, event.startUtc, event.endUtc, event.primaryElementPath])}
        />
      )}
    </Stack>
  );
}

/** Custom RTQP query: only SELECT, check and preview before step 2. Chosen — when the check passed and there is a name. */
function SqlPane({
  dataSourceId,
  picked,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly picked: PickedObject | null;
  readonly onPick: (picked: PickedObject | null) => void;
}): JSX.Element {
  const [sql, setSql] = useState(picked?.sql ?? '');
  const [name, setName] = useState(picked?.code ?? '');
  const [checked, setChecked] = useState<string | null>(picked?.sql ?? null);
  const preview = useQuery({ ...previewQuery(dataSourceId, sqlPreviewRequest(checked ?? '')), enabled: checked !== null });

  const code = name.trim();
  const ready = checked !== null && checked === sql.trim() && preview.isSuccess && code.length > 0;
  const current = picked !== null && picked.sql === checked && picked.code === code;

  useEffect(() => {
    if (ready && !current) {
      onPick({ method: 'Sql', kind: 'TemplateView', code, displayName: null, path: null, sql: checked });
    } else if (!ready && picked !== null) {
      onPick(null);
    }
  }, [ready, current, code, checked, picked, onPick]);

  return (
    <Stack gap="sm" data-wizard-sql="">
      <TextInput
        size="sm"
        label={t('piWizard.sqlName')}
        description={t('piWizard.sqlNameHint')}
        maxLength={128}
        value={name}
        onChange={(event) => setName(event.currentTarget.value)}
        data-wizard-sql-name=""
      />
      <Textarea
        label={t('piWizard.sqlQuery')}
        description={t('piWizard.sqlQueryHint')}
        autosize
        minRows={5}
        maxRows={12}
        ff="monospace"
        value={sql}
        onChange={(event) => setSql(event.currentTarget.value)}
        data-wizard-sql-text=""
      />
      <Group justify="flex-end">
        <Button
          variant="default"
          disabled={sql.trim().length === 0}
          loading={preview.isFetching}
          onClick={() => setChecked(sql.trim())}
          data-wizard-sql-check=""
        >
          {t('piWizard.sqlCheck')}
        </Button>
      </Group>
      {checked !== null && preview.isError && <SourceReadError error={preview.error} onRetry={() => void preview.refetch()} />}
      {checked !== null && preview.isSuccess && (
        <Stack gap="xs">
          <Badge color="statusSuccess" variant="light" tt="none" style={{ alignSelf: 'flex-start' }} data-wizard-sql-ok="">
            {t('piWizard.sqlOk', { columns: preview.data.columns.length })}
          </Badge>
          <PreviewTable testId="sql" columns={preview.data.columns.map((column) => column.name)} rows={preview.data.rows} />
        </Stack>
      )}
    </Stack>
  );
}