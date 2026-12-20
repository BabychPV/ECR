import type { JSX } from 'react';
import { Button, Menu } from '@mantine/core';
import { t } from '@/shared/i18n';

/** An item of the "More" menu of the template version header; `null` — no action (the right or state is lacking). */
export interface VersionMoreItem {
  readonly key: string;
  readonly label: string;
  readonly onClick: () => void;
  /** An irreversible or destructive action — in red, like the button it was. */
  readonly danger?: boolean;
}

/**
 * The "More" menu in the version constructor header (b4b; mockup `screens-templates.js`,
 * KIT §1.2: one main action + ≤ 2 secondary, the rest — in the menu).
 *
 * ⛔ A menu without items is not drawn — the same technique as `DocumentToolbar`:
 * a person without a single rare action must not open an empty list.
 *
 * ⚠ The action dialogs live OUTSIDE the menu (in the page): `Menu.Dropdown` unmounts
 * its content as soon as it closes — i.e. exactly when the dialog was supposed to open.
 */
export function VersionMoreMenu({ items }: { items: readonly (VersionMoreItem | null)[] }): JSX.Element | null {
  const shown = items.filter((item): item is VersionMoreItem => item !== null);
  if (shown.length === 0) return null;

  return (
    <Menu shadow="md" position="bottom-end" withinPortal>
      <Menu.Target>
        <Button variant="default" rightSection={<span aria-hidden="true">▾</span>} data-testid="version-more">
          {t('document.moreActions')}
        </Button>
      </Menu.Target>
      <Menu.Dropdown>
        {shown.map((item) => (
          <Menu.Item key={item.key} onClick={item.onClick} {...(item.danger === true ? { color: 'statusError' } : {})}>
            {item.label}
          </Menu.Item>
        ))}
      </Menu.Dropdown>
    </Menu>
  );
}
