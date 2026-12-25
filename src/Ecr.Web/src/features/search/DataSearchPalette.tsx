import { useId, useMemo, useState, type JSX, type KeyboardEvent } from 'react';
import {
  Box,
  Group,
  Loader,
  Modal,
  Text,
  TextInput,
  UnstyledButton,
  useComputedColorScheme,
  useMantineColorScheme,
} from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { useNavigate } from 'react-router-dom';
import { NavIcon } from '@/shared/ui/navIcons';
import { t } from '@/shared/i18n';
import { CodeText } from '@/shared/ui/CodeText';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { setNavbarCollapsed, useNavbarCollapsed } from '@/shared/theme/navbarCollapse';
import { applyDensity, setDensity, useDensity } from '@/shared/theme/preferences';
import { searchMinLength, SearchShown, type SearchHit } from './api';
import { matchCommands, type CommandItem, type PaletteScreenGroup } from './commandItems';
import { searchHitRoute, searchKinds, type SearchKind } from './searchRoute';
import { useRateLimitedSearch } from './useRateLimitedSearch';
import './CommandPalette.css';

/**
 * Command palette (UI-30): screens, shell actions and data search (BE-19).
 * Mockup — `docs/design/hybrid/kit.js` `openPalette`, `index.html` `.palette`.
 *
 * ⛔ The module is loaded ONLY via `import()` from `SearchLauncher.tsx`. It
 * lives in the shell, so a static import would land in EVERY route of the
 * `D-132` budget, and `PipelinePage` is already near the limit.
 *
 * ⚠ Built on `Modal` + `TextInput` from `@mantine/core`, not on
 * `@mantine/spotlight` and not on `Combobox`: the `Combobox` dropdown is
 * a floating layer with nowhere to float inside a dialog, and the roles
 * `combobox`/`listbox`/`group`/`option` are set explicitly here and verified
 * by a test, not entrusted to the library.
 *
 * ⛔ Scope: screens — only those in the user's menu (`groups` from
 * `AppLayout`); data — only what `GET /api/v1/search` returned. The palette makes no
 * counters, no states and no requests of its own.
 */

/**
 * Delay between the last keypress and the request. The server rate limit
 * (`ECR-REQ-0429`, 30 per 10 s) is handled by `useRateLimitedSearch`.
 */
export const SearchDebounceMs = 200;

export interface DataSearchPaletteProps {
  readonly opened: boolean;
  /** Closed without navigation (Escape, backdrop, an executed action) — focus must be returned. */
  readonly onClose: () => void;
  /** A screen or match was chosen — focus is then managed by the route transition. */
  readonly onPicked: () => void;
  /** Menu groups with items permitted to this user (UI-12). */
  readonly groups?: readonly PaletteScreenGroup[];
  /** ✎ DOCUX: text typed after Ctrl+K before the field got focus (`SearchLauncher`); appended to the field on focus. */
  readonly takeTyped?: () => string;
}

const NoGroups: readonly PaletteScreenGroup[] = [];

/** List row: a screen, an action or a data match — with a continuous number. */
interface Row {
  readonly id: string;
  readonly title: string;
  readonly hint: string;
  readonly code?: string | undefined;
  readonly icon?: string | undefined;
  readonly route?: string | undefined;
  readonly run?: (() => void) | undefined;
  readonly index: number;
}

interface Section {
  readonly key: string;
  readonly label: string;
  readonly rows: Row[];
}

/** Data group heading — the same labels as in navigation. Keys as literals. */
function kindLabel(kind: SearchKind): string {
  switch (kind) {
    case 'document':
      return t('nav.documents');
    case 'template':
      return t('nav.templates');
    case 'registry':
      return t('nav.registries');
  }
}

const KindIcon: Record<SearchKind, string> = {
  document: 'documents',
  template: 'templates',
  registry: 'registries',
};

/** Shell actions: theme, density, menu. The label says WHAT will happen. */
function useShellActions(): CommandItem[] {
  const { setColorScheme } = useMantineColorScheme();
  const scheme = useComputedColorScheme('light', { getInitialValueInEffect: false });
  const density = useDensity();
  const collapsed = useNavbarCollapsed();

  return [
    scheme === 'dark'
      ? { id: 'action-theme', section: 'actions', title: t('palette.action.themeLight'), hint: '', run: () => setColorScheme('light') }
      : { id: 'action-theme', section: 'actions', title: t('palette.action.themeDark'), hint: '', run: () => setColorScheme('dark') },
    density === 'comfortable'
      ? {
          id: 'action-density',
          section: 'actions',
          title: t('palette.action.densityCompact'),
          hint: '',
          run: () => {
            setDensity('compact');
            applyDensity('compact');
          },
        }
      : {
          id: 'action-density',
          section: 'actions',
          title: t('palette.action.densityComfortable'),
          hint: '',
          run: () => {
            setDensity('comfortable');
            applyDensity('comfortable');
          },
        },
    collapsed
      ? { id: 'action-menu', section: 'actions', title: t('palette.action.expandMenu'), hint: '', run: () => setNavbarCollapsed(false) }
      : { id: 'action-menu', section: 'actions', title: t('palette.action.collapseMenu'), hint: '', run: () => setNavbarCollapsed(true) },
  ];
}

export function DataSearchPalette({ opened, onClose, onPicked, groups = NoGroups, takeTyped }: DataSearchPaletteProps): JSX.Element {
  const navigate = useNavigate();
  const baseId = useId();
  const listId = `${baseId}-list`;

  const [query, setQuery] = useState('');
  const [debounced] = useDebouncedValue(query, SearchDebounceMs);
  const { search, waitSeconds, failed, retry } = useRateLimitedSearch(opened, query, debounced);

  const screens = useMemo<CommandItem[]>(
    () =>
      groups.flatMap((group) => {
        const groupLabel = t(group.labelKey);
        return group.items.map((screen) => ({
          id: `screen-${screen.path}`,
          section: 'screens' as const,
          title: t(screen.handle.labelKey),
          hint: groupLabel,
          icon: screen.handle.icon,
          run: () => void navigate(screen.path),
        }));
      }),
    [groups, navigate],
  );
  const actions = useShellActions();

  const term = query.trim();
  const tooShort = term.length < searchMinLength;

  const sections = useMemo<Section[]>(() => {
    const result: Section[] = [];
    let index = 0;
    const add = (key: string, label: string, rows: Omit<Row, 'index'>[]): void => {
      if (rows.length === 0) return;
      result.push({ key, label, rows: rows.map((row) => ({ ...row, index: index++ })) });
    };

    const commands = matchCommands([...screens, ...actions], query);
    add(
      'screens',
      t('palette.screens'),
      commands.filter((item) => item.section === 'screens'),
    );

    // ⚠ Data — only while the query is long enough for search: stale matches of the previous
    // text do not remain after it is erased.
    const hits: readonly SearchHit[] = tooShort ? [] : (search.data ?? []).slice(0, SearchShown);
    for (const kind of searchKinds) {
      const rows: Omit<Row, 'index'>[] = [];
      for (const hit of hits) {
        if (hit.kind !== kind) continue;
        const route = searchHitRoute(hit);
        if (route === null) continue;
        rows.push({
          id: `${hit.kind}-${String(hit.id)}`,
          title: hit.title,
          hint: '',
          code: hit.code !== hit.title ? hit.code : undefined,
          icon: KindIcon[kind],
          route,
        });
      }
      add(kind, kindLabel(kind), rows);
    }

    add(
      'actions',
      t('palette.actions'),
      commands.filter((item) => item.section === 'actions'),
    );
    return result;
  }, [screens, actions, query, tooShort, search.data]);

  const rows = useMemo(() => sections.flatMap((section) => section.rows), [sections]);

  // The cursor is bound to the row, not to the number: data that loaded later does not
  // shift the chosen screen. The chosen row is gone — the cursor goes to the first.
  const [activeId, setActiveId] = useState<string | null>(null);
  const found = rows.findIndex((row) => row.id === activeId);
  const active = rows.length === 0 ? -1 : Math.max(found, 0);
  const moveTo = (index: number): void => setActiveId(rows[index]?.id ?? null);

  const optionId = (index: number): string => `${baseId}-option-${String(index)}`;

  const reset = (): void => {
    setQuery('');
    setActiveId(null);
  };

  const close = (): void => {
    reset();
    onClose();
  };

  const pick = (row: Row): void => {
    reset();
    if (row.route !== undefined) {
      onPicked();
      void navigate(row.route);
      return;
    }
    // Screen: the transition drives focus itself. Action: the palette closes, focus goes back.
    if (row.id.startsWith('screen-')) onPicked();
    else onClose();
    row.run?.();
  };

  // a11y (WCAG 2.4.11): focus lives in the field (`aria-activedescendant`), so
  // nobody but us will scroll to the active item — without it
  // the down arrow moved the selection beyond the visible list.
  const keyMove = (index: number): void => {
    moveTo(index);
    requestAnimationFrame(() => {
      const option = document.getElementById(optionId(index));
      if (option !== null && 'scrollIntoView' in option) option.scrollIntoView({ block: 'nearest' });
    });
  };

  const handleKeyDown = (event: KeyboardEvent<HTMLInputElement>): void => {
    if (rows.length === 0) return;

    if (event.key === 'ArrowDown') {
      event.preventDefault();
      keyMove((active + 1) % rows.length);
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      keyMove((active - 1 + rows.length) % rows.length);
    } else if (event.key === 'Enter') {
      const row = rows[active];
      if (row === undefined) return;
      event.preventDefault();
      pick(row);
    }
  };

  const showList = rows.length > 0;
  const more = !tooShort && !failed && waitSeconds === null && (search.data?.length ?? 0) > SearchShown;

  // The status line speaks only about DATA SEARCH; screens and actions are visible in the list.
  let status: JSX.Element | null = null;
  if (term.length === 0) {
    status = null;
  } else if (tooShort) {
    status = <Text size="sm">{t('search.minLength', { min: searchMinLength })}</Text>;
  } else if (waitSeconds !== null) {
    // ⛔ A rate limit is neither «nothing found» nor an outage: an unobtrusive line.
    status = (
      <Text size="sm" c="dimmed">
        {t('search.rateLimited', { seconds: waitSeconds })}
      </Text>
    );
  } else if (failed) {
    status = null;
  } else if (search.isError || search.data === undefined) {
    status = (
      <Group gap="xs">
        <Loader size="xs" />
        <Text size="sm">{t('common.loading')}</Text>
      </Group>
    );
  } else if (rows.length === 0) {
    status = <Text size="sm">{t('search.empty')}</Text>;
  }

  return (
    <Modal
      opened={opened}
      onClose={close}
      title={t('palette.title')}
      withCloseButton={false}
      size={600}
      yOffset="10vh"
      padding={0}
      classNames={{ content: 'ecr-palette', header: 'ecr-palette-title', body: 'ecr-palette-main' }}
      // ⚠ Focus is returned by `SearchLauncher`: only it knows whether it closed without a choice.
      returnFocus={false}
    >
      <TextInput
        data-autofocus
        data-palette-input=""
        onFocus={() => {
          const typed = takeTyped?.() ?? '';
          if (typed.length > 0) setQuery((current) => current + typed);
        }}
        classNames={{ root: 'ecr-palette-in' }}
        variant="unstyled"
        leftSection={<SearchGlyph />}
        rightSection={<kbd aria-hidden="true">Esc</kbd>}
        rightSectionWidth={48}
        aria-label={t('search.open')}
        placeholder={t('search.placeholder')}
        value={query}
        onChange={(event) => {
          setQuery(event.currentTarget.value);
          setActiveId(null);
        }}
        onKeyDown={handleKeyDown}
        role="combobox"
        aria-autocomplete="list"
        aria-expanded={showList}
        aria-controls={showList ? listId : undefined}
        aria-activedescendant={showList && active >= 0 ? optionId(active) : undefined}
        autoComplete="off"
      />

      {/*
       * ⚠ `tabIndex={0}`: this is a scroll area, and the options are `tabIndex={-1}`
       * (chosen with arrows via `aria-activedescendant`). Without a tab stop
       * a keyboard user could not scroll a long list, and axe gives
       * `scrollable-region-focusable` (live run batch-2-a, defect 6).
       */}
      <div className="ecr-palette-body" tabIndex={0}>
        {/* ⛔ A refusal is not «nothing found»: these are two different statements. */}
        {!tooShort && failed && <ErrorAlert error={search.error} onRetry={retry} />}

        <div role="status" aria-live="polite">
          {status}
        </div>

        {showList && (
          <Box id={listId} role="listbox" aria-label={t('search.open')}>
            {sections.map((section) => (
              <div key={section.key} role="group" aria-labelledby={`${baseId}-group-${section.key}`}>
                <Text
                  id={`${baseId}-group-${section.key}`}
                  className="ecr-palette-group"
                  size="xs"
                  fw={600}
                  c="dimmed"
                  tt="uppercase"
                >
                  {section.label}
                </Text>
                {section.rows.map((row) => (
                  <UnstyledButton
                    key={row.id}
                    component="div"
                    id={optionId(row.index)}
                    className="ecr-palette-option"
                    role="option"
                    aria-selected={row.index === active}
                    data-route={row.route}
                    tabIndex={-1}
                    onMouseMove={() => {
                      if (row.index !== active) moveTo(row.index);
                    }}
                    onClick={() => pick(row)}
                  >
                    <Group gap="sm" wrap="nowrap">
                      <span className="ecr-palette-icon" aria-hidden="true">
                        {row.icon !== undefined ? <NavIcon name={row.icon} /> : <BoltGlyph />}
                      </span>
                      <Text size="sm" truncate>
                        {row.title}
                      </Text>
                      {/* Menu group — right after the name, as in the mockup (`.pi small`). */}
                      {row.hint !== '' && (
                        <Text size="xs" c="dimmed" truncate>
                          {row.hint}
                        </Text>
                      )}
                      {row.code !== undefined && (
                        <Box ml="auto">
                          <CodeText>{row.code}</CodeText>
                        </Box>
                      )}
                    </Group>
                  </UnstyledButton>
                ))}
              </div>
            ))}
          </Box>
        )}
        <ListPartNote part={more ? { shown: SearchShown, total: null } : null} narrow />
      </div>

      <div className="ecr-palette-foot" aria-hidden="true">
        <span>
          <kbd>↑</kbd> <kbd>↓</kbd> {t('palette.hintMove')}
        </span>
        <span>
          <kbd>Enter</kbd> {t('palette.hintOpen')}
        </span>
      </div>
    </Modal>
  );
}

function SearchGlyph(): JSX.Element {
  return (
    <svg width={16} height={16} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
      <circle cx="11" cy="11" r="7" />
      <path d="m20 20-3.5-3.5" />
    </svg>
  );
}

/** Action — a lightning bolt, like `bolt` in the mockup. */
function BoltGlyph(): JSX.Element {
  return (
    <svg width={16} height={16} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
      <path d="M13 3 4 14h7l-1 7 9-11h-7z" />
    </svg>
  );
}
