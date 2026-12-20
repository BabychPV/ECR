import type { JSX, ReactNode } from 'react';
import { Button, Group, Menu } from '@mantine/core';
import { Link } from 'react-router-dom';
import type { HeaderAction } from './PageHeader';

/**
 * The action cluster in the page header — **a separate module exactly for the budget**
 * (`D-132`: 250 KB gzip per route), not for decomposition.
 *
 * ⛔ Why this one. `PageHeader` stands on EVERY page, so everything that
 * lies in it statically lands in all 24 route chunks. Extending the header
 * added +0.6 KB gzip there (measured: `TemplateVersionPage` 249.8 → 250.4 without
 * the other changes), and two routes that stood half a kilobyte from the limit
 * went over it. The action cluster is the biggest part of this growth and the only one
 * that can be extracted WITHOUT consequences for accessibility.
 *
 * ⛔ The left block (title, `badge`, `count`, `meta`, `back`) cannot be extracted, and
 * this is not forgetfulness. `<Title ref>` lives in it, which takes focus
 * (`FV-14.19`). A lazy left block would give one of two bad outcomes:
 * `fallback` with a copy of the heading → the heading is REMOUNTED when the module
 * arrives, `ref` moves to the new node, and the focus effect has already run —
 * focus is lost forever; `fallback={null}` → the header is empty until the
 * chunk arrives, i.e. the route announcement to the screen reader is late by a whole network
 * round trip. Both are a regression of what this PR was obliged not to touch.
 *
 * ⚠ Here too — why the `fallback` of this `Suspense` is exactly `actions`, not `null`:
 * 24 existing pages pass actions EXACTLY via this prop, and they must stay on
 * screen unchanged. The new buttons appear a frame later — the same
 * trade-off already accepted for `DocumentGrid` (`lazy()`, comment
 * `scripts/check-bundle-budget.mjs`).
 *
 * ⚠ `import type { HeaderAction }` back into `PageHeader` does NOT create a cycle:
 * under `verbatimModuleSyntax` a type import is erased by the compiler entirely.
 */

/** How many `secondary` buttons stay visible (directive No. 15, §2). */
const MaxInlineSecondary = 2;

export default function PageHeaderActions({
  actions,
  primary,
  secondary,
  more,
  moreLabel,
}: {
  readonly actions?: ReactNode;
  readonly primary?: HeaderAction | undefined;
  readonly secondary?: readonly HeaderAction[] | undefined;
  readonly more?: readonly HeaderAction[] | undefined;
  readonly moreLabel: string;
}): JSX.Element {
  /*
   * ⛔ The limit is exactly here: TWO secondary buttons stay visible, the THIRD
   * removes all three from view. Not "the third goes to the menu and two stay" —
   * otherwise two ways of reaching neighboring actions would stand side by side,
   * and the user would have to remember which of them is where.
   */
  const inline = secondary ?? [];
  const overflow = inline.length > MaxInlineSecondary;
  const menuItems = [...(overflow ? inline : []), ...(more ?? [])];

  return (
    <Group gap="xs" wrap="nowrap">
      {actions}

      {!overflow && inline.map((action) => actionButton(action, 'default'))}

      {primary !== undefined && actionButton(primary, 'filled')}

      {menuItems.length > 0 && (
        <Menu shadow="md" position="bottom-end" withinPortal>
          <Menu.Target>
            <Button variant="default">{moreLabel}</Button>
          </Menu.Target>

          <Menu.Dropdown>
            {menuItems.map((action) =>
              action.href === undefined ? (
                <Menu.Item
                  key={action.label}
                  disabled={action.disabled === true}
                  onClick={action.onClick}
                >
                  {action.label}
                </Menu.Item>
              ) : (
                <Menu.Item
                  key={action.label}
                  component={Link}
                  to={action.href}
                  disabled={action.disabled === true}
                >
                  {action.label}
                </Menu.Item>
              ),
            )}
          </Menu.Dropdown>
        </Menu>
      )}
    </Group>
  );
}

/**
 * Action button.
 *
 * ⚠ `variant` is set EXPLICITLY, not left to the Mantine default: the `L1` rule
 * (one main action per screen) is checked by the screen test via `data-variant`,
 * and the attribute appears only when the prop is passed.
 *
 * ⚠ There is no fixed width (`FV-14.30`): labels come in three languages.
 */
function actionButton(action: HeaderAction, variant: 'filled' | 'default'): JSX.Element {
  if (action.href !== undefined) {
    return (
      <Button
        key={action.label}
        component={Link}
        to={action.href}
        variant={variant}
        disabled={action.disabled === true}
      >
        {action.label}
      </Button>
    );
  }

  return (
    <Button
      key={action.label}
      variant={variant}
      onClick={action.onClick}
      disabled={action.disabled === true}
    >
      {action.label}
    </Button>
  );
}
