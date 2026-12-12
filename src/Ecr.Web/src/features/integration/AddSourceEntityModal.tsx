import { useState, type JSX } from 'react';
import {
  Anchor,
  Badge,
  Button,
  Group,
  Loader,
  Modal,
  Paper,
  SegmentedControl,
  Stack,
  Text,
  TextInput,
} from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQueries, useQueryClient } from '@tanstack/react-query';
import type { components } from '@/api/schema';
import type { SourceEntityStatus } from '@/api/types';
import {
  catalogKind,
  catalogKindHint,
  catalogKindLabel,
  catalogLabel,
  fetchSourceCatalog,
  isChoosable,
  isNavigable,
  isTruncatedMarker,
  templateNameOf,
  type SourceCatalogItem,
} from '@/features/mapping/piafCatalogApi';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { Hint } from '@/shared/ui/Hint';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { createSourceEntity, SourceEntitiesQueryKey } from './sourceEntityApi';
import { KeyedKinds } from './KeyAttributeModal';

type RegistrySourceKind = components['schemas']['RegistrySourceKind'];

/** Рівень стежки каталогу: шлях для сервера й підпис для людини. */
interface TrailStep {
  readonly path: string;
  readonly label: string;
}

/**
 * Адреса збору позиції каталогу: шлях, що починається з `?`, — навігаційний токен (`?element=<ID>`, `?template=…`;
 * `?` заборонений в іменах AF), а не адреса, тож `null`.
 *
 * ⛔ Огляд #1092: елемент під шаблоном має шлях `?element=<GUID>`, і збережений як `entityPath` він давав збору пару
 * (`?element=…`, …) → нуль точок, а синку довідника — нічого. Ідентичність елемента для збору — його `code` (ім'я).
 */
export function collectionPath(path: string | null): string | null {
  return path === null || path.length === 0 || path.startsWith('?') ? null : path;
}

/**
 * Значок «ⓘ» з підказкою (PI-FLOW-A, AC-5): кожен елемент вікна пояснено ru/en/kz.
 *
 * ⚠ `Hint focusable`, а не `title`: `title` недосяжний з клавіатури й на дотику.
 */
export function InfoMark({ hint, name }: { readonly hint: string; readonly name: string }): JSX.Element {
  return (
    <Hint label={hint} focusable>
      <Text component="span" size="xs" c="dimmed" role="img" aria-label={name} data-info-mark="">
        ⓘ
      </Text>
    </Hint>
  );
}

/**
 * Форма «Додати сутність збору» (`ФВ-13.11`, `ФВ-13.13`).
 *
 * ⛔ Імені не вводять руками: сутність обирається з каталогу джерела. Код,
 * вписаний руками, відрізняється від справжнього одним символом рівно тоді,
 * коли це найважче помітити, — і збір за ним «успішно» віддає нуль точок.
 *
 * ✎ PI-FLOW-A (`D-597`, колега людини 09.12): «Вибрано» — угорі, закріплене, з видом, ланцюгом власників і шляхом
 * (раніше — під списком, і показувало ім'я елемента `0001` замість атрибута); пошук у гілці (раніше `search: ''`);
 * вибір «хто master» (External/Hybrid/Local; раніше завжди `null`); стежка підписана іменами, а не технічними шляхами;
 * кожен вид позиції і кожен елемент вікна має підказку; після «Add» — «що далі».
 *
 * ⚠ Не `PiAfCatalogPicker` із мапінгу: той завершує вибір лише АТРИБУТОМ (поле
 * мапінгу), а сутність збору — це найчастіше ЕЛЕМЕНТ AF. Кеш сторінок каталогу
 * спільний із тим переглядачем (той самий ключ і та сама форма даних).
 */
export function AddSourceEntityModal({
  dataSourceId,
  sourceName,
  opened,
  onClose,
  existing = [],
}: {
  readonly dataSourceId: number;
  readonly sourceName: string;
  /** Сутності цього з'єднання: атрибут шаблону можна завести, лише коли сутність-шаблон уже є (власник). */
  readonly existing?: readonly SourceEntityStatus[];
  readonly opened: boolean;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();

  /** Стежка поточного рівня; порожня — корінь каталогу. */
  const [trail, setTrail] = useState<readonly TrailStep[]>([]);
  const [chosen, setChosen] = useState<SourceCatalogItem | null>(null);
  const [search, setSearch] = useState('');
  const [sourceKind, setSourceKind] = useState<RegistrySourceKind>('External');
  const [keyAttribute, setKeyAttribute] = useState('');
  const term = useDebouncedFilter(search.trim());

  const path = trail.length === 0 ? null : (trail[trail.length - 1]?.path ?? null);

  const create = useMutation({
    // ⚠ Відмову показує `ErrorAlert` у рендері — без `handled` сітка додала б тост (L9-01).
    meta: { handled: true },
    mutationFn: (item: SourceCatalogItem) =>
      createSourceEntity({
        dataSourceId,
        code: item.code,
        displayName: item.displayName,
        entityPath: collectionPath(item.path),
        kind: catalogKind(item),
        sourceKind,
        keyAttribute: KeyedKinds.has(catalogKind(item)) && keyAttribute.trim().length > 0 ? keyAttribute.trim() : null,
      }),
    onSuccess: (_entity, item) => {
      void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey });
      void queryClient.invalidateQueries({ queryKey: DataSourcesQueryKey });
      notifications.show({
        title: t('sources.entityCreated'),
        message: t('piflow.addedNext', { name: catalogLabel(item) }),
        autoClose: 12000,
      });
      setChosen(null);
      onClose();
    },
  });

  const goTo = (next: readonly TrailStep[]): void => {
    setTrail(next);
    setSearch('');
  };

  const chosenKind = chosen === null ? null : catalogKind(chosen);

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      title={t('sources.addEntityTitle', { name: sourceName })}
      size="xl"
    >
      <Stack gap="sm" data-add-entity={dataSourceId}>
        {/* ⛔ AC-5: «Вибрано» — угорі й закріплене: після «Choose» не треба гортати в кінець списку. */}
        <Paper
          withBorder
          p="xs"
          pos="sticky"
          top={0}
          bg="var(--mantine-color-body)"
          style={{ zIndex: 2 }}
          data-entity-chosen={chosen?.code ?? ''}
          aria-live="polite"
        >
          <Group gap="xs" wrap="nowrap" align="flex-start">
            <Text size="sm" fw={600}>
              {t('piflow.chosen')}
            </Text>
            <InfoMark name={t('piflow.chosen')} hint={t('piflow.chosenHint')} />
            {chosen === null || chosenKind === null ? (
              <Text size="sm" c="dimmed">
                {t('piflow.chosenNothing')}
              </Text>
            ) : (
              <Stack gap="xs">
                <Group gap="xs" wrap="nowrap">
                  <Badge variant="light">{catalogKindLabel(chosenKind)}</Badge>
                  <Text size="sm">{t('sources.entityChosen', { code: catalogLabel(chosen) })}</Text>
                </Group>
                {collectionPath(chosen.path) !== null && (
                  <Text size="xs" c="dimmed" ff="monospace">
                    {collectionPath(chosen.path)}
                  </Text>
                )}
              </Stack>
            )}
          </Group>
        </Paper>

        <Text size="sm" c="dimmed">
          {t('sources.addEntityHint')} {t('piflow.treeHint')}
        </Text>

        <Group gap="xs" wrap="nowrap">
          <Hint label={t('piflow.upHint')}>
            <Button size="xs" variant="default" disabled={trail.length === 0} onClick={() => goTo(trail.slice(0, -1))}>
              {t('sources.catalogUp')}
            </Button>
          </Hint>
          <Text size="xs" component="div" data-catalog-path={path ?? ''}>
            <Anchor component="button" type="button" size="xs" onClick={() => goTo([])} disabled={trail.length === 0}>
              {t('sources.catalogRoot')}
            </Anchor>
            {trail.map((step, index) => (
              <span key={step.path}>
                {' › '}
                {index === trail.length - 1 ? (
                  <span>{step.label}</span>
                ) : (
                  <Anchor component="button" type="button" size="xs" onClick={() => goTo(trail.slice(0, index + 1))}>
                    {step.label}
                  </Anchor>
                )}
              </span>
            ))}
          </Text>
          <InfoMark name={t('sources.catalogRoot')} hint={t('piflow.pathHint')} />
        </Group>

        <TextInput
          size="xs"
          label={t('piflow.search')}
          placeholder={t('piflow.searchPlaceholder')}
          description={t('piflow.searchHint')}
          value={search}
          onChange={(event) => setSearch(event.currentTarget.value)}
          data-catalog-search=""
        />

        {/* ⚠ `key` — рівень і пошук: сторінки іншого рівня чи іншого пошуку тут не значать нічого. */}
        {opened && (
          <CatalogLevel
            key={`${path ?? ''}|${term}`}
            dataSourceId={dataSourceId}
            path={path}
            term={term}
            existing={existing}
            chosenCode={chosen?.code ?? null}
            onOpen={(item) => goTo([...trail, { path: item.path ?? '', label: item.code }])}
            onChoose={setChosen}
          />
        )}

        <Stack gap="xs">
          <Group gap="xs">
            <Text size="sm" fw={500} id={`piflow-source-kind-${dataSourceId}`}>
              {t('piflow.sourceKind')}
            </Text>
            <InfoMark name={t('piflow.sourceKind')} hint={t('piflow.sourceKindHint')} />
          </Group>
          <SegmentedControl
            size="xs"
            aria-labelledby={`piflow-source-kind-${dataSourceId}`}
            value={sourceKind}
            onChange={(value) => setSourceKind(value as RegistrySourceKind)}
            data={[
              { value: 'External', label: t('piflow.sourceKindExternal') },
              { value: 'Hybrid', label: t('piflow.sourceKindHybrid') },
              { value: 'Local', label: t('piflow.sourceKindLocal') },
            ]}
            data-source-kind=""
          />
        </Stack>

        {chosenKind !== null && KeyedKinds.has(chosenKind) && (
          <TextInput
            size="xs"
            maxLength={128}
            label={t('piflow.keyAttribute')}
            placeholder={t('piflow.keyAttributePlaceholder')}
            description={t('piflow.keyAttributeHint')}
            value={keyAttribute}
            onChange={(event) => setKeyAttribute(event.currentTarget.value)}
            data-key-attribute=""
          />
        )}

        {create.error !== null && <ErrorAlert error={create.error} />}

        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={chosen === null}
            loading={create.isPending}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): власник тримає діалог змонтованим, «Cancel» вибір не скидає — кнопка закритого `Modal`
              // (~200 мс у DOM) заводила сутність збору вже після відмови.
              if (!opened || create.isPending) return;
              if (chosen !== null) create.mutate(chosen);
            }}
            data-add-entity-save=""
          >
            {t('sources.addEntity')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

/**
 * Один рівень каталогу: сторінки, дочитані курсором.
 *
 * ⚠ Сторінки — список курсорів у стані, позиції — похідні від `useQueries`
 * (той самий прийом, що в `PiAfCatalogPicker`): друга копія кешу в стані
 * розійшлася б із ним при першому ж перечитуванні.
 */
function CatalogLevel({
  dataSourceId,
  path,
  term,
  existing,
  chosenCode,
  onOpen,
  onChoose,
}: {
  readonly dataSourceId: number;
  readonly path: string | null;
  /** Рядок пошуку — уже після debounce (`useDebouncedFilter` у власника). */
  readonly term: string;
  readonly existing: readonly SourceEntityStatus[];
  readonly chosenCode: string | null;
  readonly onOpen: (item: SourceCatalogItem) => void;
  readonly onChoose: (item: SourceCatalogItem) => void;
}): JSX.Element {
  const [cursors, setCursors] = useState<readonly (string | null)[]>([null]);

  const pages = useQueries({
    queries: cursors.map((cursor) => ({
      queryKey: ['piaf-catalog', dataSourceId, path ?? '', term, cursor] as const,
      queryFn: () => fetchSourceCatalog(dataSourceId, { path, search: term, cursor }),
      // D11: каталог — інтерактивний вибір, не тло. Глобальне правило повторює 5xx двічі з
      // паузою (503 джерела → причина лише через ~20 с); тут людина сама натисне «повторити».
      retry: false,
    })),
  });

  const failed = pages.find((page) => page.isError);
  if (failed !== undefined) {
    return <ErrorAlert error={failed.error} onRetry={() => void failed.refetch()} />;
  }

  const items = pages.flatMap((page) => page.data?.items ?? []);
  const last = pages[pages.length - 1];
  const next = last?.data?.nextCursor ?? null;

  if (pages[0]?.isPending === true) return <Loader size="sm" />;

  if (items.length === 0) {
    return (
      <Text size="sm" c="dimmed" data-catalog-empty="">
        {t('sources.catalogEmpty')}
      </Text>
    );
  }

  return (
    <Stack gap="xs" data-catalog-level={path ?? ''}>
      {items.map((item) => {
        // ⛔ Маркер «показано перші N» — не позиція: ні вибору, ні відкриття, ні бейджа.
        if (isTruncatedMarker(item)) {
          return (
            <Text key="truncated" size="xs" c="dimmed" data-catalog-truncated="">
              {t('piflow.truncated', { count: item.displayName ?? '' })}
            </Text>
          );
        }

        const kind = catalogKind(item);
        const selected = item.code === chosenCode;

        return (
          <Group
            key={`${kind}:${item.path ?? ''}|${item.code}`}
            gap="xs"
            wrap="nowrap"
            data-catalog-item={item.code}
            data-catalog-kind={kind}
            data-catalog-selected={selected ? 'true' : undefined}
          >
            <Hint label={catalogKindHint(kind)} focusable>
              <Badge variant={selected ? 'filled' : 'light'} color="gray">
                {catalogKindLabel(kind)}
              </Badge>
            </Hint>
            <Text size="sm" fw={selected ? 600 : undefined}>
              {catalogLabel(item)}
            </Text>
            {item.unitSymbol !== null && item.unitSymbol.length > 0 && (
              <Text size="xs" c="dimmed">
                {item.unitSymbol}
              </Text>
            )}

            {isNavigable(item) && (
              <Anchor component="button" type="button" size="sm" onClick={() => onOpen(item)}>
                {t('sources.catalogOpenLevel')}
              </Anchor>
            )}

            {(kind === 'TemplateAttribute' ? hasOwner(item, existing) : isChoosable(item)) ? (
              <Anchor component="button" type="button" size="sm" onClick={() => onChoose(item)}>
                {t('sources.catalogChoose')}
              </Anchor>
            ) : kind === 'TemplateAttribute' ? (
              <Text size="xs" c="dimmed" data-catalog-not-choosable="" data-catalog-needs-template="">
                {t('piflow.addTemplateFirst', { template: templateNameOf(item) ?? '' })}
              </Text>
            ) : (
              <Text size="xs" c="dimmed" data-catalog-not-choosable="">
                {t('piflow.notChoosable')}
              </Text>
            )}
          </Group>
        );
      })}

      {next !== null && (
        <Button
          size="xs"
          variant="subtle"
          loading={last?.isFetching === true}
          onClick={() => setCursors((prev) => [...prev, next])}
        >
          {t('sources.catalogMore')}
        </Button>
      )}
    </Stack>
  );
}

/** Чи є в з'єднанні сутність-шаблон, якому належить атрибут шаблону (код сутності = ім'я шаблону). */
function hasOwner(item: SourceCatalogItem, existing: readonly SourceEntityStatus[]): boolean {
  const template = templateNameOf(item);

  return template !== null && existing.some((entity) => entity.kind === 'ElementTemplate' && entity.code === template);
}
