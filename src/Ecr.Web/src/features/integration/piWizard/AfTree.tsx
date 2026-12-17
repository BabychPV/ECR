import { useState, type JSX } from 'react';
import { ActionIcon, Badge, Box, Button, Group, Paper, Skeleton, Stack, Text, UnstyledButton } from '@mantine/core';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import {
  catalogKind,
  fetchSourceCatalog,
  isTruncatedMarker,
  type CatalogKind,
  type SourceCatalogItem,
} from '@/features/mapping/piafCatalogApi';
import { t } from '@/shared/i18n';
import { KindBadge } from './KindBadge';
import { SourceReadError } from './SourceReadError';
import { chainOf, focusKind, type PickedFocus, type PickedObject } from './wizardModel';
import { elementPathsQuery, eventTemplatesQuery } from './wizardQueries';

/*
 * ✎ all1217-pi-data-flow (PI-FLOW v2, людина 17.12): дерево AF у майстрі «Add PI data» — шаблон → атрибути шаблону й
 * елементи (сторінками, лише коли розгорнуто) → атрибути елемента. Будь-яке джерело PI і будь-який шаблон: усе з
 * каталогу, нічого не зашито. Обране — закріплене вгорі (`ChosenBar`): вид, `шаблон › елемент › атрибут`, повний шлях AF.
 */

/** Ключ кешу вузла дерева (`?template=…`, `?element=…`). */
export const afTreeNodeKey = (dataSourceId: number, path: string) => ['piaf-catalog', dataSourceId, 'af-tree', path] as const;

/** Що обрано в дереві: шаблон (`focus` немає), атрибут шаблону, елемент чи атрибут елемента. */
export interface TreePick {
  readonly template: SourceCatalogItem;
  readonly focus: PickedFocus | undefined;
}

/** Ім'я атрибута з коду позиції (`шаблон|атрибут`, `елемент|атрибут`). */
function attributeOf(item: SourceCatalogItem): string {
  return item.code.slice(item.code.lastIndexOf('|') + 1);
}

/** `ID` елемента з вузла `?element=<ID>`; інакше — `null`. */
export function elementIdOf(item: SourceCatalogItem): string | null {
  const prefix = '?element=';
  return item.path !== null && item.path.startsWith(prefix) ? item.path.slice(prefix.length) : null;
}

/** Корінь дерева: шаблони елементів і шаблони подій (сторінками, з пошуком у рівні). */
export function AfTree({
  dataSourceId,
  rootItems,
  chosen,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly rootItems: readonly SourceCatalogItem[];
  readonly chosen: PickedObject | null;
  readonly onPick: (pick: TreePick) => void;
}): JSX.Element {
  const groups: readonly CatalogKind[] = ['ElementTemplate', 'EventTemplate'];

  return (
    <Stack gap="xs" data-af-tree="">
      {groups.map((kind) => {
        const own = rootItems.filter((item) => catalogKind(item) === kind);

        return (
          <Box key={kind} data-wizard-group={kind}>
            <Text size="xs" c="dimmed" tt="uppercase" mt="xs" mb="xs" fw={500}>
              {kind === 'ElementTemplate' ? t('piWizard.groupElementTemplates') : t('piWizard.groupEventTemplates')}
            </Text>
            {own.length === 0 ? (
              <Text size="xs" c="dimmed" px="xs" data-wizard-group-empty={kind}>
                {t('piWizard.groupEmpty')}
              </Text>
            ) : (
              own.map((item) => (
                <TemplateRow key={`${kind}:${item.code}`} dataSourceId={dataSourceId} item={item} chosen={chosen} onPick={onPick} />
              ))
            )}
          </Box>
        );
      })}
    </Stack>
  );
}

function Toggle({ open, label, onToggle }: { readonly open: boolean; readonly label: string; readonly onToggle: () => void }): JSX.Element {
  return (
    <ActionIcon
      size="xs"
      variant="subtle"
      aria-expanded={open}
      aria-label={open ? t('piflow2.collapse', { name: label }) : t('piflow2.expand', { name: label })}
      onClick={onToggle}
      data-af-toggle={label}
    >
      <Text size="xs" span aria-hidden>
        {open ? '▾' : '▸'}
      </Text>
    </ActionIcon>
  );
}

function Row({
  label,
  sub,
  selected,
  onClick,
  marker,
  depth,
  toggle,
}: {
  readonly label: string;
  readonly sub?: string | undefined;
  readonly selected: boolean;
  readonly onClick: () => void;
  readonly marker: string;
  readonly depth: number;
  readonly toggle?: JSX.Element | undefined;
}): JSX.Element {
  return (
    <Group gap="xs" wrap="nowrap" pl={depth === 0 ? 0 : depth === 1 ? 'md' : 'xl'} data-af-row={marker}>
      {toggle ?? <Box w={18} />}
      <UnstyledButton
        onClick={onClick}
        px="xs"
        py="xs"
        style={{ flex: 1, minWidth: 0, borderRadius: 'var(--mantine-radius-sm)' }}
        bg={selected ? 'var(--mantine-primary-color-light)' : 'transparent'}
        aria-pressed={selected}
        data-af-item={marker}
        data-wizard-item={depth === 0 ? label : undefined}
        data-wizard-selected={selected ? 'true' : undefined}
      >
        <Text size="sm" truncate="end" title={sub === undefined ? label : `${label} · ${sub}`} fw={selected ? 600 : undefined}>
          {label}
          {sub !== undefined && (
            <Text span size="xs" c="dimmed">
              {' '}
              {sub}
            </Text>
          )}
        </Text>
      </UnstyledButton>
    </Group>
  );
}

function TemplateRow({
  dataSourceId,
  item,
  chosen,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly item: SourceCatalogItem;
  readonly chosen: PickedObject | null;
  readonly onPick: (pick: TreePick) => void;
}): JSX.Element {
  const [open, setOpen] = useState(false);
  const kind = catalogKind(item);
  const isChosen = chosen !== null && chosen.method !== 'Sql' && chosen.code === item.code;

  return (
    <Box>
      <Row
        label={item.code}
        selected={isChosen && chosen.focus === undefined}
        onClick={() => onPick({ template: item, focus: undefined })}
        marker={`template:${item.code}`}
        depth={0}
        toggle={<Toggle open={open} label={item.code} onToggle={() => setOpen(!open)} />}
      />
      {open && kind === 'ElementTemplate' && (
        <ElementTemplateNode dataSourceId={dataSourceId} template={item} chosen={isChosen ? chosen : null} onPick={onPick} />
      )}
      {open && kind === 'EventTemplate' && (
        <EventTemplateNode dataSourceId={dataSourceId} template={item} chosen={isChosen ? chosen : null} onPick={onPick} />
      )}
    </Box>
  );
}

function Loading(): JSX.Element {
  return (
    <Stack gap="xs" pl="xl" data-af-loading="">
      <Skeleton h={18} />
      <Skeleton h={18} />
    </Stack>
  );
}

/** Вузол шаблону елементів: атрибути шаблону (раз) і елементи — сторінками по 50 («ще»). */
function ElementTemplateNode({
  dataSourceId,
  template,
  chosen,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly template: SourceCatalogItem;
  readonly chosen: PickedObject | null;
  readonly onPick: (pick: TreePick) => void;
}): JSX.Element {
  const path = template.path ?? `?template=${template.code}`;
  const node = useInfiniteQuery({
    queryKey: afTreeNodeKey(dataSourceId, path),
    queryFn: ({ pageParam }) => fetchSourceCatalog(dataSourceId, { path, search: '', cursor: pageParam }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.nextCursor,
    retry: false,
    staleTime: 300_000,
  });

  if (node.isError) return <SourceReadError error={node.error} onRetry={() => void node.refetch()} />;
  if (node.isPending) return <Loading />;

  const items = node.data.pages.flatMap((page) => page.items);
  const attributes = items.filter((item) => catalogKind(item) === 'TemplateAttribute');
  const elements = items.filter((item) => catalogKind(item) === 'Element');
  const truncated = items.some(isTruncatedMarker);
  const repeated = new Set(
    elements.map((e) => e.code.toLowerCase()).filter((name, index, all) => all.indexOf(name) !== index),
  );

  return (
    <Stack gap="xs" data-af-node={template.code}>
      <Text size="xs" c="dimmed" pl="xl" mt="xs">
        {t('piflow2.templateAttributes', { count: String(attributes.length) })}
      </Text>
      {attributes.map((attribute) => {
        const name = attributeOf(attribute);
        const selected = chosen?.focus?.elementId === null && chosen.focus.attribute === name;

        return (
          <Row
            key={`a:${attribute.code}`}
            label={name}
            sub={attribute.unitSymbol ?? undefined}
            selected={selected}
            onClick={() =>
              onPick({ template, focus: { elementId: null, elementName: null, attribute: name, dataType: attribute.dataType ?? null } })
            }
            marker={`template-attribute:${name}`}
            depth={2}
          />
        );
      })}
      <Text size="xs" c="dimmed" pl="xl" mt="xs">
        {t('piflow2.templateElements', { count: String(elements.length) })}
      </Text>
      {elements.map((element) => (
        <ElementRow
          key={`e:${element.path ?? element.code}`}
          dataSourceId={dataSourceId}
          template={template}
          element={element}
          repeated={repeated.has(element.code.toLowerCase())}
          chosen={chosen}
          onPick={onPick}
        />
      ))}
      {node.hasNextPage && (
        <Button
          size="xs"
          variant="subtle"
          ml="xl"
          style={{ alignSelf: 'flex-start' }}
          loading={node.isFetchingNextPage}
          onClick={() => void node.fetchNextPage()}
          data-af-more={template.code}
        >
          {t('sources.catalogMore')}
        </Button>
      )}
      {truncated && (
        <Text size="xs" c="dimmed" pl="xl" data-af-truncated="">
          {t('piflow2.nodeTruncated')}
        </Text>
      )}
    </Stack>
  );
}

function ElementRow({
  dataSourceId,
  template,
  element,
  repeated,
  chosen,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly template: SourceCatalogItem;
  readonly element: SourceCatalogItem;
  readonly repeated: boolean;
  readonly chosen: PickedObject | null;
  readonly onPick: (pick: TreePick) => void;
}): JSX.Element {
  const [open, setOpen] = useState(false);
  const elementId = elementIdOf(element);
  const sameElement = chosen?.focus !== undefined && chosen.focus.elementId !== null && chosen.focus.elementId === elementId;

  return (
    <Box>
      <Row
        label={element.code}
        sub={repeated ? t('piflow2.nameRepeats') : undefined}
        selected={sameElement && chosen?.focus?.attribute === null}
        onClick={() =>
          onPick({ template, focus: { elementId, elementName: element.code, attribute: null, dataType: null } })
        }
        marker={`element:${elementId ?? element.code}`}
        depth={1}
        toggle={elementId === null ? undefined : <Toggle open={open} label={element.code} onToggle={() => setOpen(!open)} />}
      />
      {open && elementId !== null && (
        <ElementAttributes
          dataSourceId={dataSourceId}
          template={template}
          element={element}
          elementId={elementId}
          chosenAttribute={sameElement ? (chosen?.focus?.attribute ?? null) : null}
          onPick={onPick}
        />
      )}
    </Box>
  );
}

function ElementAttributes({
  dataSourceId,
  template,
  element,
  elementId,
  chosenAttribute,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly template: SourceCatalogItem;
  readonly element: SourceCatalogItem;
  readonly elementId: string;
  readonly chosenAttribute: string | null;
  readonly onPick: (pick: TreePick) => void;
}): JSX.Element {
  const path = `?element=${elementId}`;
  const node = useQuery({
    queryKey: [...afTreeNodeKey(dataSourceId, path), 'single'] as const,
    queryFn: () => fetchSourceCatalog(dataSourceId, { path, search: '', cursor: null }),
    retry: false,
    staleTime: 300_000,
  });

  if (node.isError) return <SourceReadError error={node.error} onRetry={() => void node.refetch()} />;
  if (node.isPending) return <Loading />;

  return (
    <Stack gap="xs" data-af-element={elementId}>
      {node.data.items
        .filter((item) => !isTruncatedMarker(item))
        .map((attribute) => {
          const name = attributeOf(attribute);

          return (
            <Row
              key={attribute.code}
              label={name}
              sub={attribute.unitSymbol ?? undefined}
              selected={chosenAttribute === name}
              onClick={() =>
                onPick({
                  template,
                  focus: { elementId, elementName: element.code, attribute: name, dataType: attribute.dataType ?? null },
                })
              }
              marker={`attribute:${name}`}
              depth={2}
            />
          );
        })}
    </Stack>
  );
}

/** Вузол шаблону подій: атрибути шаблону (і первинного елемента) — з переліку шаблонів подій. */
function EventTemplateNode({
  dataSourceId,
  template,
  chosen,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly template: SourceCatalogItem;
  readonly chosen: PickedObject | null;
  readonly onPick: (pick: TreePick) => void;
}): JSX.Element {
  const templates = useQuery(eventTemplatesQuery(dataSourceId));

  if (templates.isError) return <SourceReadError error={templates.error} onRetry={() => void templates.refetch()} />;
  if (templates.isPending) return <Loading />;

  const attributes = templates.data.find((candidate) => candidate.templateName === template.code)?.attributes ?? [];

  return (
    <Stack gap="xs" data-af-node={template.code}>
      {attributes.length === 0 && (
        <Text size="xs" c="dimmed" pl="xl">
          {t('piWizard.groupEmpty')}
        </Text>
      )}
      {attributes.map((attribute) => (
        <Row
          key={attribute.name}
          label={attribute.name}
          sub={attribute.sourceUnitSymbol ?? undefined}
          selected={chosen?.focus?.attribute === attribute.name}
          onClick={() =>
            onPick({
              template,
              focus: { elementId: null, elementName: null, attribute: attribute.name, dataType: attribute.dataType ?? null },
            })
          }
          marker={`event-attribute:${attribute.name}`}
          depth={2}
        />
      ))}
    </Stack>
  );
}

/**
 * Обране — закріплене над деревом (людина 09.12: «чому при натисненні choose я маю листати в кінець»): вид, ланцюг
 * власників і повний шлях AF елемента (один запит на обраний елемент).
 */
export function ChosenBar({
  dataSourceId,
  picked,
  onClear,
}: {
  readonly dataSourceId: number;
  readonly picked: PickedObject | null;
  readonly onClear: () => void;
}): JSX.Element {
  const elementId = picked?.focus?.elementId ?? null;
  const paths = useQuery({ ...elementPathsQuery(dataSourceId, elementId ?? ''), enabled: elementId !== null });

  return (
    <Paper
      withBorder
      p="xs"
      radius="sm"
      bg="var(--mantine-primary-color-light)"
      style={{ position: 'sticky', top: 0, zIndex: 1 }}
      data-wizard-chosen=""
      aria-live="polite"
    >
      {picked === null ? (
        <Text size="xs" c="dimmed" data-wizard-chosen-empty="">
          {t('piflow2.chosenNone')}
        </Text>
      ) : (
        <Stack gap="xs">
          <Group gap="xs" wrap="nowrap" justify="space-between">
            <Group gap="xs" wrap="nowrap" style={{ minWidth: 0 }}>
              <KindBadge kind={focusKind(picked)} size="xs" />
              <Text size="sm" fw={600} truncate="end" title={chainOf(picked)} data-wizard-chosen-chain="">
                {chainOf(picked)}
              </Text>
            </Group>
            <Button size="compact-xs" variant="subtle" onClick={onClear} data-wizard-chosen-clear="">
              {t('piflow2.chosenClear')}
            </Button>
          </Group>
          {elementId !== null && (
            <Text size="xs" ff="monospace" c="dimmed" style={{ wordBreak: 'break-all' }} data-wizard-chosen-path="">
              {paths.isPending
                ? t('piflow2.pathLoading')
                : paths.isError || paths.data.paths.length === 0
                  ? t('piflow2.pathUnknown')
                  : `${paths.data.paths[0] ?? ''}${picked.focus?.attribute === null || picked.focus?.attribute === undefined ? '' : `|${picked.focus.attribute}`}`}
            </Text>
          )}
          {elementId !== null && paths.isSuccess && paths.data.paths.length > 1 && (
            <Text size="xs" c="dimmed" data-wizard-chosen-also="">
              {t('piflow2.pathAlso', { paths: paths.data.paths.slice(1).join('; ') })}
            </Text>
          )}
          {picked.focus?.attribute !== null && picked.focus?.attribute !== undefined && (
            <Badge size="xs" variant="outline" tt="none" style={{ alignSelf: 'flex-start' }} data-wizard-chosen-note="">
              {t('piflow2.attributeGoesWithTemplate', { template: picked.code })}
            </Badge>
          )}
        </Stack>
      )}
    </Paper>
  );
}
