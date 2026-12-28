import { useState, type JSX } from 'react';
import {
  Alert,
  Anchor,
  Badge,
  Box,
  Button,
  Group,
  Loader,
  Modal,
  Stack,
  Text,
  TextInput,
} from '@mantine/core';
import { useQueries } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { joinedError } from '@/shared/ui/failedRead';
import { keptRead } from '@/shared/ui/keptRead';
import { problemText } from '@/shared/ui/problemText';
import {
  CatalogPermission,
  catalogLabel,
  catalogValueOf,
  fetchSourceCatalog,
  isAttribute,
  catalogKind,
  catalogKindLabel,
  isNavigable,
  isTruncatedMarker,
  isSourceOutage,
  type SourceCatalogItem,
} from './piafCatalogApi';

/**
 * "Pick from catalogue" button next to the mapping source path field (`FR-13.13`).
 *
 * ⛔ Before it, the person typed the AF path by hand: a string of 60-120 characters with
 * backslashes and a vertical bar before the attribute. A typo
 * in it is not rejected by anything: collection goes "successfully", zero points, and
 * in the run log such a mapping is indistinguishable from a healthy one
 * (`MappingGaps.brokenHint`, `NoData`). So the price of a typo is a month
 * of an empty column and a reconciliation that looks for the cause in the wrong place.
 *
 * ⛔ There is NO button without the `Integration.Manage` permission: the server requires it on
 * the catalogue, and a button that is guaranteed to yield `403` promises what will not happen.
 * This is not a replacement for the server check, which remains the only decision.
 *
 * ⚠ The component is separate (not a branch inside the form) on purpose: the mapping form
 * exists also where the connection is unknown, and then it must neither query the profile
 * nor know about the catalogue at all.
 */
export function PiAfCatalogButton({
  dataSourceId,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly onPick: (value: string) => void;
}): JSX.Element | null {
  const session = useSession();
  const [opened, setOpened] = useState(false);

  if (!can(session.data, CatalogPermission)) return null;

  return (
    <Group gap="xs">
      <Button variant="default" onClick={() => setOpened(true)}>
        {t('mapping.catalogOpen')}
      </Button>

      <PiAfCatalogPicker
        dataSourceId={dataSourceId}
        opened={opened}
        onClose={() => setOpened(false)}
        onPick={(item) => {
          onPick(catalogValueOf(item));
          setOpened(false);
        }}
      />
    </Group>
  );
}

/**
 * Browser of the PI AF name catalogue: a tree with lazy expansion, search and
 * page-by-page reading ahead by cursor.
 *
 * ⚠ A tree, not a table and not a single `Select`. The AF catalogue is hierarchical and
 * uneven: the root has dozens of elements, a single node has thousands of
 * attributes. A flat list would force pulling everything, and a `Select` with search
 * would lose exactly what people come here for: WHICH node owns an
 * attribute with the same name as a neighbour's.
 *
 * ⛔ `L2`: closed by default: while `opened` is false, Mantine renders
 * nothing, and no request goes to the foreign system.
 *
 * ⚠ Search is applied EXPLICITLY (Enter or a button), not on every letter: behind the
 * field there is a request to a foreign system with a 10 s timeout, and a request on
 * every keystroke is a dozen simultaneous calls to PI for a single word.
 */
function PiAfCatalogPicker({
  dataSourceId,
  opened,
  onClose,
  onPick,
}: {
  readonly dataSourceId: number;
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly onPick: (item: SourceCatalogItem) => void;
}): JSX.Element {
  const [draft, setDraft] = useState('');
  const [search, setSearch] = useState('');

  const clearSearch = (): void => {
    setDraft('');
    setSearch('');
  };

  return (
    <Modal opened={opened} onClose={onClose} title={t('mapping.catalogTitle')} size="lg">
      <Stack gap="sm">
        <Text size="sm" c="dimmed">
          {t('mapping.catalogHint')}
        </Text>

        <Group gap="xs" align="end" wrap="nowrap">
          <TextInput
            miw={220}
            style={{ flexGrow: 1 }}
            label={t('mapping.catalogSearch')}
            value={draft}
            onChange={(event) => setDraft(event.currentTarget.value)}
            onKeyDown={(event) => {
              if (event.key === 'Enter') {
                event.preventDefault();
                setSearch(draft.trim());
              }
            }}
          />

          <Button variant="default" onClick={() => setSearch(draft.trim())}>
            {t('mapping.catalogSearchApply')}
          </Button>
        </Group>

        {/* ⚠ `key` resets both the accumulated pages and the expanded nodes: a search
            result is a different tree, and the previous cursor means
            nothing in it. Reset by key, not by an effect: derived state that
            has to be synchronised by hand would itself be the source of extra
            re-renders. */}
        <CatalogLevel
          key={search}
          dataSourceId={dataSourceId}
          path={null}
          search={search}
          onPick={onPick}
          onClearSearch={clearSearch}
        />
      </Stack>
    </Modal>
  );
}

/**
 * One level of the tree: pages of this level, read ahead by cursor.
 *
 * ⛔ Pages live as a LIST OF CURSORS in state, and the collected items are derived from
 * `useQueries`. Accumulating the items themselves in state (via an effect on data
 * arrival) would mean holding a second copy of the cache that diverges from it on
 * any refetch, and exactly such an effect produces the "data → state →
 * render → data" loop.
 */
function CatalogLevel({
  dataSourceId,
  path,
  search,
  onPick,
  onClearSearch,
}: {
  readonly dataSourceId: number;
  readonly path: string | null;
  readonly search: string;
  readonly onPick: (item: SourceCatalogItem) => void;
  readonly onClearSearch: () => void;
}): JSX.Element {
  // An empty string is the first page; then cursors from server responses.
  const [cursors, setCursors] = useState<readonly string[]>(['']);

  const pages = useQueries({
    queries: cursors.map((cursor) => ({
      queryKey: ['piaf-catalog', dataSourceId, path ?? '', search, cursor] as const,
      queryFn: () =>
        fetchSourceCatalog(dataSourceId, {
          path,
          search,
          cursor: cursor.length === 0 ? null : cursor,
        }),
      retry: false,
    })),
  });

  // F322: a level that was read before stays when a new reading fails; `failure` is what takes its place.
  const { lost, notice } = keptRead(...pages);
  const failure = lost === null ? null : joinedError(...pages);
  const items = pages.flatMap((page) => page.data?.items ?? []);
  const nextCursor = pages.at(-1)?.data?.nextCursor ?? null;

  const retry = (): void => {
    for (const page of pages) void page.refetch();
  };

  /*
   * ⛔ The "source is not responding" state comes FIRST, and it is not a form error.
   * `503`/`502` say that the foreign system is silent; under the path field such a
   * message would read as "you entered the wrong thing", and it cannot be fixed in the field.
   * So there is a separate block with the reason and "retry", while the rest of the
   * interface (search, the mapping form, manual path entry) stays
   * working (`FR-14.24`: there are no dead-end screens).
   */
  if (failure !== null && isSourceOutage(failure)) {
    const shown = problemText(failure);

    return (
      <Alert
        color="statusWarning"
        title={t('mapping.catalogUnavailable')}
        data-catalog-state="unavailable"
      >
        <Stack gap="xs" align="flex-start">
          <Text size="sm">{t('mapping.catalogUnavailableHint')}</Text>

          {/* The reason is named by the server: only it knows whether this is a timeout or
              the source is down (`catalogTimeout` / `catalogUnavailable`). */}
          {shown.detail !== null && <Text size="sm">{shown.detail}</Text>}

          <Button variant="default" onClick={retry}>
            {t('common.retry')}
          </Button>
        </Stack>
      </Alert>
    );
  }

  // The remaining failures (403, 404, 422, network failure) are an ordinary request failure with a code
  // and correlation: they are fixed not by retrying but by contacting support.
  if (failure !== null) return <ErrorAlert error={failure} onRetry={retry} />;

  if (pages.some((page) => page.isPending)) return <Loader size="sm" />;

  /*
   * ⛔ `L10`: three different empty states, three different answers. "The filter found
   * nothing" gives an action (clear the filter), "the source returned nothing" explains
   * where to look for the cause, and "no permission" never gets here at all: without
   * `Integration.Manage` there is no button that opens this window.
   */
  if (items.length === 0) {
    return search.length === 0 ? (
      <Stack gap="xs" data-catalog-state="empty">
        <Text size="sm" c="dimmed">
          {t('mapping.catalogEmpty')}
        </Text>
        <Text size="sm" c="dimmed">
          {t('mapping.catalogEmptyHint')}
        </Text>
      </Stack>
    ) : (
      <Stack gap="xs" align="flex-start" data-catalog-state="search-empty">
        <Text size="sm" c="dimmed">
          {t('mapping.catalogSearchEmpty')}
        </Text>
        <Button variant="default" onClick={onClearSearch}>
          {t('mapping.catalogSearchClear')}
        </Button>
      </Stack>
    );
  }

  return (
    <Stack gap="xs" data-catalog-level={path ?? ''}>
      {notice}
      {/* PI-FLOW-A: a template attribute, a view and an event template are never a mapping field: only a template (expand),
          an element (expand) and an attribute (select). */}
      {items.filter(isTruncatedMarker).map((marker) => (
        <Text key="truncated" size="xs" c="dimmed" data-catalog-truncated="">
          {t('piflow.truncated', { count: marker.displayName ?? '' })}
        </Text>
      ))}
      {items.filter(isMappable).map((item) => (
        <CatalogRow
          key={`${item.kind}:${item.path ?? item.code}`}
          dataSourceId={dataSourceId}
          item={item}
          search={search}
          onPick={onPick}
          onClearSearch={onClearSearch}
        />
      ))}

      {nextCursor !== null && (
        <Group gap="xs">
          <Button
            variant="subtle"
            onClick={() => setCursors((prev) => [...prev, nextCursor])}
          >
            {t('mapping.catalogMore')}
          </Button>
        </Group>
      )}
    </Stack>
  );
}

/**
 * Catalogue row: an element that expands, or an attribute that completes the selection.
 *
 * ⚠ An attribute is a leaf node by the contract definition (`kind: "Attribute"`), and
 * it is the one that has a unit. `unitSymbol` is shown here, not in a single "type"
 * column: the source unit is what a silent change is caught by at the integration
 * boundary (`ECR-INT-0422`), and it has to be visible BEFORE the mapping is created.
 */
function CatalogRow({
  dataSourceId,
  item,
  search,
  onPick,
  onClearSearch,
}: {
  readonly dataSourceId: number;
  readonly item: SourceCatalogItem;
  readonly search: string;
  readonly onPick: (item: SourceCatalogItem) => void;
  readonly onClearSearch: () => void;
}): JSX.Element {
  const [expanded, setExpanded] = useState(false);
  const label = catalogLabel(item);

  if (isAttribute(item)) {
    return (
      <Group gap="xs" wrap="nowrap" data-catalog-attribute={item.path ?? item.code}>
        {/* A button, not a click on the row: the row is unreachable from the keyboard. */}
        <Anchor component="button" type="button" size="sm" onClick={() => onPick(item)}>
          {label}
        </Anchor>

        <Badge variant="light" color="gray">
          {t('mapping.catalogAttribute')}
        </Badge>

        {/* `D15-06`: no unit means no empty line either. */}
        {item.unitSymbol !== null && item.unitSymbol.length > 0 && (
          <Text size="xs" c="dimmed">
            {item.unitSymbol}
          </Text>
        )}

        {item.dataType !== null && item.dataType.length > 0 && (
          <Text size="xs" c="dimmed">
            {item.dataType}
          </Text>
        )}
      </Group>
    );
  }

  /*
   * ⛔ Children are read ONLY on expansion and ONLY with this node's path.
   * Without `path` the server returns the roots (`BrowseSourceCatalogHandler`), i.e. an
   * expanded node would show itself together with its neighbours, and that would look
   * not like a client defect but like a strange hierarchy in the source.
   */
  const canExpand = isNavigable(item);

  return (
    <Stack gap="xs">
      <Group gap="xs" wrap="nowrap" data-catalog-element={item.path ?? item.code}>
        <Button
          size="xs"
          variant="subtle"
          disabled={!canExpand}
          aria-expanded={expanded}
          onClick={() => setExpanded((prev) => !prev)}
        >
          {expanded ? t('mapping.catalogCollapse') : t('mapping.catalogExpand')}
        </Button>

        <Text size="sm">{label}</Text>

        <Badge variant="light" color="gray">
          {catalogKind(item) === 'ElementTemplate' ? catalogKindLabel('ElementTemplate') : t('mapping.catalogElement')}
        </Badge>
      </Group>

      {expanded && item.path !== null && (
        <Box pl="lg">
          <CatalogLevel
            dataSourceId={dataSourceId}
            path={item.path}
            search={search}
            onPick={onPick}
            onClearSearch={onClearSearch}
          />
        </Box>
      )}
    </Stack>
  );
}

/** Whether the item can be on the path to a mapping field (PI-FLOW-A, `D-597`). */
function isMappable(item: SourceCatalogItem): boolean {
  if (isTruncatedMarker(item)) return false;
  const kind = catalogKind(item);

  return kind === 'Attribute' || kind === 'Element' || kind === 'ElementTemplate';
}
