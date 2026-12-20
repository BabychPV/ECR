import { Fragment, type CSSProperties, type JSX, type ReactNode } from 'react';
import { Button, Group, Menu, Skeleton, VisuallyHidden } from '@mantine/core';
import { t } from '@/shared/i18n';
import './documentToolbar.css';

/**
 * Action row of the document page (UI-14; mockup `docs/design/hybrid/screen-document.js`,
 * `renderActions` + `renderSave`; KIT §1 item 2 "one primary action, ≤ 2 secondary,
 * the rest in the More menu").
 *
 * On the left — state (sheet chip, progress, save state in words); on the right — actions
 * in mockup order: secondary → "More" → primary.
 *
 * ⛔ Human screenshot (1290 px): all actions sat in ONE flat row together with the
 * period field in the header, and when space ran short flex wrapped them one by one —
 * "Delete document" ended up alone on the second row under the period field, apart
 * from the rest. Hence two rules that remain:
 * - the period field is in the header next to the title, and the actions are a SEPARATE row;
 * - the actions on the right are ONE group with `wrap="nowrap"`: when space runs short the
 *   whole group wraps as a unit (under the state on the left), not one button from the middle. There are now
 *   at most four of them (two secondary, "More", primary), so the group fits.
 *
 * ⛔ The position of the action group does NOT depend on the state content (e2e-stand 14.11, `submissionTargetLive.spec.ts`: "More"
 * jumped to another row, y 148 → 124). The state had content width, so at the wrap boundary (row 996 px, state ~500, actions
 * ~510) the save label decided whether the actions fit alongside: "All changes saved" (~88 px) — actions on the
 * second row, "Read-only" (~50 px) — on the first. Now (`documentToolbar.css`):
 * - the state has a CONSTANT flex basis and grows into the rest of the row: whether the action group wraps is decided only by the width of the row
 *   and of the group itself; when the state is cramped, IT wraps inside itself (the save label goes under the progress);
 * - the action group is pinned to the top of the row rather than centered: a two-line state does not shift it vertically.
 */
export function DocumentToolbar({
  status,
  children,
  more,
  primary,
  pending = false,
  fixedActions = false,
  tools,
  below,
}: {
  /** Document and sheet state on the left (chip, progress, save). */
  readonly status?: ReactNode;
  /** Secondary actions (≤ 2) before the menu. */
  readonly children?: ReactNode;
  /** "More" menu items; `null` — no action (rights/state). */
  readonly more: readonly (JSX.Element | null)[];
  /** The screen's primary action (one `primary`, `L1`). */
  readonly primary?: ReactNode;
  /**
   * ✎ D-441 CLS: the actions are not yet in their final form (the server has not said whether and which period to submit) — a skeleton instead of them.
   * See `ActionsPlaceholder`.
   */
  readonly pending?: boolean;
  /**
   * ✎ doc-header-redesign (mockup v5): an action block of CONSTANT width (≥1181 px, `docHead.css`) — buttons change inside it, and
   * the block itself does not move when switching months.
   */
  readonly fixedActions?: boolean;
  /**
   * ✎ doc-head-a2 (mockup A″): tools next to the actions — "Issues · Discussion · History" (the inspector's place); they stand before
   * the action block and are NOT replaced by the skeleton while the actions load.
   */
  readonly tools?: ReactNode;
  /**
   * ✎ fx-sheet-header-ui (human, live b89: "move Discussion and History under the Approve buttons"): secondary tools — a separate
   * row UNDER the action buttons, on the right (the place of the inspector's Discussion · History). The row is always in the same node as the actions, so it does not move
   * them and does not depend on the content.
   */
  readonly below?: ReactNode;
}): JSX.Element {
  const items = more.filter((item): item is JSX.Element => item !== null);

  return (
    <Group
      justify="space-between"
      align="center"
      gap="md"
      data-testid="document-toolbar"
      style={{ rowGap: 'var(--mantine-spacing-xs)' }}
    >
      <Group gap="md" data-testid="document-status" className="ecr-doc-status" style={{ rowGap: 'var(--mantine-spacing-xs)' }}>
        {status}
      </Group>

      {tools !== undefined && (
        <Group gap="xs" wrap="nowrap" ml="auto" className="ecr-doc-tools" data-testid="document-head-tools">
          {tools}
        </Group>
      )}

      {/* ✎ fx-sheet-header-ui: actions + the "Discussion · History" row under them — one column, pinned to the right. */}
      <div className="ecr-doc-right" data-testid="document-right" {...(tools === undefined ? { style: { marginInlineStart: 'auto' } } : {})}>
        {/* ⚠ The actions container is the same node in both the skeleton and the final form: only the content is replaced. */}
        <Group
          gap="xs"
          wrap="nowrap"
          data-testid="document-actions"
          className={fixedActions ? 'ecr-doc-actions ecr-doc-actions--fixed' : 'ecr-doc-actions'}
        >
          {pending ? <ActionsPlaceholder /> : <ActionsContent items={items} primary={primary}>{children}</ActionsContent>}
        </Group>

        {below !== undefined && (
          <div className="ecr-doc-below" data-testid="document-head-below">
            {below}
          </div>
        )}
      </div>
    </Group>
  );
}

/**
 * Skeleton of the action row while its final form is unknown (✎ D-441 CLS).
 *
 * ⛔ Why the skeleton INSTEAD of the actions, and not only in place of "Submit". The primary action stands to the right of "More", and the action group is
 * pinned to the right edge: anything that appears to the right of "More" shifts it left, and if wider than the row —
 * wraps the whole group down. The width of the final "Submit" cannot be known in advance: it names the period the server
 * chose ("Submit: September 2026" ≠ "Submit: May 2026"), and there may also be ▾ and "Next to submit: …" (D-441). So
 * a constant-width "Submit" stub would only reduce the jump, not remove it. A late "Submit" shifted "More" by
 * ~200 px between mouse press and release, and the click was lost (e2e-stand 39994116932, 40023308269). Now "More" (like the
 * rest of the actions) appears at once in its final place and no longer moves; the skeleton takes roughly the same
 * space, so the row under it does not jump.
 *
 * ⚠ Not buttons: no action that can be pressed "blindly" before the response (it would submit the wrong period). For
 * the screen reader — a hidden "loading" label in `role="status"`, as in `AsyncBoundary` (`FR-14.25`): empty
 * rectangles are not audible by themselves. The shape is "Validate · More · Submit" (mockup UI-14, draft).
 */
function ActionsPlaceholder(): JSX.Element {
  return (
    <Group gap="xs" wrap="nowrap" role="status" aria-busy="true" data-testid="document-actions-pending">
      <VisuallyHidden>{t('common.loading')}</VisuallyHidden>
      <Skeleton height={36} radius="sm" style={placeholderSize(88)} />
      <Skeleton height={36} radius="sm" style={placeholderSize(96)} />
      <Skeleton height={36} radius="sm" style={placeholderSize(176)} data-testid="document-submit-placeholder" />
    </Group>
  );
}

/**
 * ✎ fg5 (b11): the stub width is a flex-basis, not `width`. A fixed `width` enters the min-content of the action row (88 + 96 + 176
 * + gaps ≈ 380 px), so at 375 px the page scrolled sideways by ~5 px during loading; a basis with `min-width: 0`
 * gives the same width on a wide screen and shrinks on a narrow one.
 */
function placeholderSize(px: number): CSSProperties {
  return { flex: `0 1 ${String(px)}px`, minWidth: 0 };
}

/** Final actions: secondary → "More" → primary. */
function ActionsContent({
  children,
  items,
  primary,
}: {
  readonly children?: ReactNode;
  readonly items: readonly JSX.Element[];
  readonly primary?: ReactNode;
}): JSX.Element {
  return (
    <>
      {children}

      {/* ⛔ A menu without items is not drawn: an operator with no rare action
          does not have to open an empty list to find that out. */}
      {items.length > 0 && (
        <Menu shadow="md" position="bottom-end" withinPortal>
          <Menu.Target>
            <Button
              variant="default"
              rightSection={<span aria-hidden="true">▾</span>}
              data-testid="document-more"
              style={{ flexShrink: 0 }}
            >
              {t('document.moreActions')}
            </Button>
          </Menu.Target>

          <Menu.Dropdown>
            {/* ⚠ The order of items is constant (set by the page), so the index is an honest key. */}
            {items.map((item, index) => (
              <Fragment key={index}>{item}</Fragment>
            ))}
          </Menu.Dropdown>
        </Menu>
      )}

      {primary}
    </>
  );
}

/**
 * A group of elements that wraps AS A WHOLE.
 *
 * ⚠ An empty group (everything hidden by rights or state) is hidden by CSS
 * (`:empty`, `documentToolbar.css`): an empty flex element would take up a gap,
 * and on wrap — a separate empty row.
 */
export function ActionGroup({
  name,
  children,
}: {
  readonly name: string;
  readonly children: ReactNode;
}): JSX.Element {
  return (
    <Group gap="xs" wrap="nowrap" data-action-group={name} className="ecr-action-group">
      {children}
    </Group>
  );
}
