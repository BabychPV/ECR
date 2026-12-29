import { Suspense, useContext, useEffect, useRef, useState, type JSX, type ReactNode } from 'react';
import { Anchor, Group, Stack, Text, Title } from '@mantine/core';
import { Link } from 'react-router-dom';
import { PageDescriptionContext } from './pageDescription';
import { announceRoute } from './RouteAnnouncer';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { RouteHeadingClass } from '@/shared/theme/routeHeading';
import { interactedSinceRouteStart } from '@/shared/a11y/routeInteraction';
import { InlineNotLoaded, lazyPart, type NotLoadedProps } from './lazyPart';

/** The buttons the page gave itself stay, as while the part is loading. */
function ActionsNotLoaded({ onRetry, again = false, part }: NotLoadedProps<{ readonly actions?: ReactNode }>): JSX.Element {
  return <>{part.actions}<InlineNotLoaded onRetry={onRetry} again={again} /></>;
}

/**
 * ⛔ The action cluster is BEHIND `import()`, and that is a budget requirement (`D-132`), not taste.
 *
 * `PageHeader` stands on every page, so everything static in it lands in all
 * 24 route chunks. Measured on `TemplateVersionPage` (limit 250.0 KB gzip):
 * widening the header cost +0.6 KB to EVERY route, and two routes that
 * stood half a kilobyte from the limit went over it. Buttons, menu and
 * `actionButton` are the biggest part of this growth; the reasons why the left
 * block stays here and does not follow are described in `PageHeaderActions.tsx`.
 *
 * ⚠ `fallback={actions}`, not `null`: 24 existing pages pass actions exactly
 * via the `actions` prop, and they must be on screen from the first frame. The new buttons
 * appear a frame later — and only the pages that
 * ordered them pay for it.
 */
const PageHeaderActions = lazyPart(() => import('./PageHeaderActions'), ActionsNotLoaded);

/**
 * Whether the person's last interaction was from the keyboard (`X-37`).
 *
 * ⛔ The heading receives focus PROGRAMMATICALLY (below), and Chromium draws
 * `:focus-visible` on it whenever there was no keyboard focus before
 * — i.e. after opening an address, refreshing the page, navigating from a bookmark.
 * On the live stand a frame stood around the title of every screen after navigating
 * by MOUSE, and read as a selected, "active" element, which it is not.
 *
 * ⚠ So focus visibility is now decided by OUR modality tracking, not
 * the browser heuristic: `focus({ focusVisible })` (FocusOptions). If the
 * person came by keyboard — the ring stays (quiet, `motion.css`), and they see
 * where `Tab` will continue from; by mouse or from the address — focus moves the same way
 * (the screen reader announces the screen), but without a frame.
 *
 * ⚠ Module state, not React: this is a property of the tab session, not of the
 * component; listeners stand in the capture phase to see the event before
 * any `stopPropagation`.
 */
let keyboardModality = false;

if (typeof document !== 'undefined') {
  document.addEventListener(
    'keydown',
    (event) => {
      if (!event.metaKey && !event.ctrlKey && !event.altKey) keyboardModality = true;
    },
    true,
  );
  document.addEventListener(
    'pointerdown',
    () => {
      keyboardModality = false;
    },
    true,
  );
}

/**
 * Action in the page header (`KIT.md` §6.4: `{label, icon, onClick|href, id}`).
 *
 * ⛔ Exactly a DESCRIPTION of the action, not a ready node. A ready `ReactNode` cannot be turned
 * into a menu item: the rule "more than 2 `secondary` — into the menu" (directive No. 15, §2,
 * Layer 2) requires knowing the LABEL and the ACTION separately, and from an arbitrary node they cannot
 * be extracted. The existing `actions` prop (node) stays and loses nothing — it
 * simply does not take part in the overflow into the menu.
 */
export interface HeaderAction {
  /** Label of the button or menu item. Comes as a prop, not from the catalog: the header
   *  does not know which exact string this screen needs. */
  readonly label: string;

  /** Action. Either it or `href` — not both. */
  readonly onClick?: (() => void) | undefined;

  /** Navigation instead of an action; an application route, not an external address. */
  readonly href?: string | undefined;

  /** An unavailable action stays VISIBLE and explained — the caller hides it
   *  when the right is absent entirely. */
  readonly disabled?: boolean | undefined;
}

export interface PageHeaderProps {
  /** Screen title: it also receives focus, it is also announced. */
  readonly title: string;

  /** Arbitrary actions on the right — existing prop, behavior unchanged. */
  readonly actions?: ReactNode;

  /** Status badge next to the title (`StatusBadge` etc.). */
  readonly badge?: ReactNode;

  /** How many objects are on the screen. */
  readonly count?: number | undefined;

  /** Explanation line under the title — in human language, not code. */
  readonly meta?: ReactNode;

  /**
   * What this screen is and what to do here — in one or two sentences under the title (UI-11,
   * `KIT.md` §6.4 `subtitle`). Without the prop, the route explanation is used
   * (`handle.descriptionKey`, `PageDescriptionContext`); `null` — without
   * an explanation even where the route has one.
   */
  readonly description?: string | null | undefined;

  /** "← Back to …" for a nested page. `label` — the WHOLE text: the words
   *  "Back to" are not in the catalog, and a key must not be invented here. */
  readonly back?: { readonly label: string; readonly href: string } | undefined;

  /** The main action of the screen. Exactly one (`L1`), and it is the `filled` one. */
  readonly primary?: HeaderAction | undefined;

  /** Secondary actions. More than two — all go into the menu (`PageHeaderActions.tsx`). */
  readonly secondary?: readonly HeaderAction[] | undefined;

  /** Actions that belong only in the menu. */
  readonly more?: readonly HeaderAction[] | undefined;

  /** Menu button label. A literal by default for the same reason as
   *  `notificationCloseButtonProps` in `notify.ts`: the key is not yet in the catalog
   *  (`09-seed.sql`), and `t()` on a nonexistent key would show the screen reader
   *  `⟦…⟧` instead of the button name. */
  readonly moreLabel?: string | undefined;

  /** ✎ C-14: reserve the height of two lines for the explanation — for pages where tabs with different explanations sit under the header. */
  readonly reserveDescriptionLines?: boolean | undefined;

  /**
   * ✎ doc-head-a2 (mockup A″, state 33): a long title is one line with an ellipsis, the full one in `title` (document page: on the right
   * in the same row, the months strip). Without the prop — as before (the title wraps).
   */
  readonly clampTitle?: boolean | undefined;
}

/**
 * Page title with room for actions on the right.
 *
 * ⛔ The title also **takes focus** when the screen opens (`FR-14.19`).
 * A keyboard user after navigating ends up "nowhere": focus stays on the
 * menu item of the previous screen, and `Tab` leads them through the navigation again —
 * i.e. every navigation costs them a dozen key presses.
 *
 * ⛔ The extension (directive No. 15, §2, Layer 2) does NOT touch focus or
 * announcement: both effects remain verbatim the same, and all the new content is
 * rendered around the same `<Title order={1} size="h3" ref tabIndex={-1}>`. The test
 * `pages/__tests__/ChangePasswordPage.pageHeader.test.tsx` (focus, `tabindex`,
 * `aria-live`, EXACTLY one heading) stayed without any edit — that was the
 * acceptance criterion.
 *
 * ⛔ `D15-06`: an element without data is not rendered. No "just in case" wrappers —
 * without `badge`/`count`/`meta`/`description`/`back`/actions the markup is verbatim the same as before the
 * extension. An empty `<div>` is not free: it eats margin and breaks
 * `justify="space-between"`.
 */
/**
 * The first header after the page loads has not yet seen any navigation. Afterwards this is `false`.
 */
let coldLoad = true;

/**
 * Whether the person has already set focus themselves while the header (lazy chunks, data) was arriving.
 *
 * ⛔ The header took focus UNCONDITIONALLY at the moment of mounting. But it does not mount immediately:
 * the route chunk and data arrive later than the first frame, and during that time the person
 * could already have put the cursor into a grid cell (then `focusin` OUTSIDE the grid disarms
 * the clipboard paste, `bodyPaste` — e2e `gridPasteAfterEditor`) or pressed Enter
 * on the menu collapse button (focus fell onto `h1`, WCAG 2.4.3, e2e `navbarCollapse`).
 *
 * Focus "not of a person" is `body` / `main` / a node that no longer exists. Everything else is the person's
 * choice, and we do not take it away:
 *   — inside the page content (`main`) — always: navigation between screens removes the old content
 *     before the header effect, so focus there is already `body`;
 *   — outside it (menu) — only on the FIRST mount after load: later
 *     focus on a menu link is the very navigation for which the header takes focus.
 */
function userAlreadyMovedFocus(heading: HTMLElement | null): boolean {
  const firstMount = coldLoad;
  coldLoad = false;

  // ⛔ Focus could have only TEMPORARILY fallen onto `body`: Escape in the cell editor removes the field together
  // with focus, and a header that mounted in that gap would take it away from the grid (e2e
  // `gridPasteAfterEditor`, escape). The person has already acted on the screen — the header does not interfere.
  if (interactedSinceRouteStart()) return true;

  const active = document.activeElement;
  if (active === null || active === document.body || active === document.documentElement) return false;
  if (!active.isConnected || active === heading) return false;
  if (active.tagName === 'MAIN') return false;

  if (heading?.closest('main')?.contains(active) === true) return true;

  return firstMount;
}

export function PageHeader({
  title,
  actions,
  badge,
  count,
  meta,
  description,
  back,
  primary,
  secondary,
  more,
  moreLabel = 'More',
  reserveDescriptionLines = false,
  clampTitle = false,
}: PageHeaderProps): JSX.Element {
  const heading = useRef<HTMLHeadingElement>(null);
  const focused = useRef(false);
  const routeDescriptionKey = useContext(PageDescriptionContext);
  const explanation =
    description !== undefined
      ? description
      : routeDescriptionKey !== undefined
        ? t(routeDescriptionKey)
        : null;

  // ⚠ `X-37`: live, Chromium ignores `focusVisible: false` and still draws
  // `:focus-visible` after programmatic focus. So when focus was moved by the
  // application itself, not after the keyboard, the frame is also removed by our own style — until the first
  // `blur`: a person who goes on by Tab gets the usual ring on the next
  // element, and the heading itself is neither a button nor a field.
  const [quietFocus, setQuietFocus] = useState(false);

  useEffect(() => {
    // ⛔ Exactly ONCE per mount. The document page title
    // is refined after the data loads, and focus on every title change
    // would yank the cursor out of a field in which the user is already typing.
    if (focused.current) return;

    focused.current = true;
    if (userAlreadyMovedFocus(heading.current)) return;
    // ⚠ `focusVisible` — see `keyboardModality` above (`X-37`).
    if (!keyboardModality) setQuietFocus(true);
    // ✎ 27.11 (periodNavBounds): `preventScroll` — focus for the screen reader, but without scrolling: the document heading mounts
    // again after switching the period (skeleton → document), and focus dragged the page up over the saved position.
    heading.current?.focus({ focusVisible: keyboardModality, preventScroll: true } as FocusOptions);
  }, []);

  useEffect(() => {
    announceRoute(title);
  }, [title]);

  const headingNode = (
    /*
     * ⚠ `tabIndex={-1}`: the heading takes focus programmatically, but does NOT become
     * a stop in Tab traversal. Otherwise every screen would add to the user
     * an extra key press on the way to the first field.
     */
    <Title
      // a11y (axe `page-has-heading-one`): the screen heading is the only `h1`;
      // sections under it are `h2`. Appearance — `size="h3"`, as before.
      order={1}
      size="h3"
      ref={heading}
      tabIndex={-1}
      className={RouteHeadingClass}
      style={quietFocus ? { outline: 'none' } : undefined}
      data-quiet-focus={quietFocus ? '' : undefined}
      onBlur={() => setQuietFocus(false)}
      {...(clampTitle ? { lineClamp: 1, title } : {})}
    >
      {title}
    </Title>
  );

  const titleRow =
    shown(badge) || count !== undefined ? (
      <Group gap="xs" wrap="nowrap">
        {headingNode}
        {badge}
        {count !== undefined && (
          <Text size="sm" c="dimmed">
            {formatNumber(count)}
          </Text>
        )}
      </Group>
    ) : (
      headingNode
    );

  const left =
    back === undefined && !shown(meta) && !shown(explanation) ? (
      titleRow
    ) : (
      <Stack gap="xs">
        {back !== undefined && (
          <Anchor component={Link} to={back.href} size="sm">
            {`← ${back.label}`}
          </Anchor>
        )}
        {titleRow}
        {/* ⚠ The explanation comes AFTER the heading in the markup: focus and the route announcement
            (`FV-14.19`) stay on the heading, the screen reader reaches the explanation
            on the next line. Two lines and ~70 characters — the mockup (`.page-sub`). */}
        {shown(explanation) && (
          <Text
            size="sm"
            c="dimmed"
            maw="70ch"
            lineClamp={2}
            // ✎ C-14 (P-1206-FULL-UI-PASS): under the header there are tabs with different explanations (Security: role / grants /
            // people), and one line instead of two raised the tab strip by ~19 px. Room for both lines — only there
            // (`reserveDescriptionLines`), not on every page: otherwise a one-line explanation left ~20 px of emptiness.
            mih={reserveDescriptionLines ? `calc(2 * var(--mantine-line-height-sm) * var(--mantine-font-size-sm))` : undefined}
            // ✎ DOCUX (UI review 27.11, Permit types): an explanation truncated to two lines — in full in the tooltip.
            {...(typeof explanation === 'string' ? { title: explanation } : {})}
            data-testid="page-description"
          >
            {explanation}
          </Text>
        )}
        {shown(meta) && (
          <Text size="sm" c="dimmed">
            {meta}
          </Text>
        )}
      </Stack>
    );

  /*
   * ⛔ The check is exactly HERE, not inside the lazy module: if `import()`
   * stood unconditionally, all 24 routes would request it and extracting would give
   * nothing. A page that asks for no new actions goes exactly the same way as before the
   * extension.
   */
  const wantsActions =
    primary !== undefined || (secondary?.length ?? 0) > 0 || (more?.length ?? 0) > 0;

  const right = wantsActions ? (
    <Suspense fallback={actions}>
      <PageHeaderActions
        actions={actions}
        primary={primary}
        secondary={secondary}
        more={more}
        moreLabel={moreLabel}
      />
    </Suspense>
  ) : (
    actions
  );

  return (
    <Group justify="space-between" mb="md">
      {left}
      {right}
    </Group>
  );
}

/**
 * Whether this node has anything to render (`D15-06`).
 *
 * ⚠ The check does not reduce to `!== undefined`: `null`, `false` and an empty
 * string are ordinary conditional-render values at the caller
 * (`badge={isDraft && <StatusBadge …/>}`), and each of them would produce an empty
 * wrapper with margin around nothing.
 */
function shown(node: ReactNode): boolean {
  return node !== undefined && node !== null && node !== false && node !== '';
}
