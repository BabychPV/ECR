import type { JSX, ReactNode } from 'react';
import { ActionIcon, Badge, Button, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import './settingsList.css';

/**
 * ✎ project-general-ui (layout `docs/design/hybrid/project-settings`, human 18.12: "you crammed everything in and did not follow
 * the mockup"): a General tab group — heading and "setting" rows. A group with no rows is not drawn.
 */
export function SettingsGroup({
  id,
  title,
  children,
}: {
  /** Group identifier: `data-settings-group` and the base of the heading id. */
  readonly id: string;
  readonly title: string;
  readonly children: ReactNode;
}): JSX.Element {
  const headId = `project-settings-group-${id}`;

  return (
    <section className="ecr-sgroup" aria-labelledby={headId} data-settings-group={id}>
      <h2 className="ecr-sgroup-head" id={headId}>
        {title}
      </h2>
      {children}
    </section>
  );
}

/** A circle with a question mark (14 px, `currentColor`): no new dependencies — app icons are drawn as inline SVG. */
function HelpIcon(): JSX.Element {
  return (
    <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
      <circle cx="12" cy="12" r="10" />
      <path d="M9.1 9a3 3 0 0 1 5.8 1c0 2-3 2.5-3 4.5" />
      <path d="M12 18h.01" />
    </svg>
  );
}

/**
 * A setting row: a label with "?" (the explanation is not on the page), the value, a short status and one action. The long explanation
 * of the action lives in the dialog the action opens.
 *
 * ⚠ `actionName` — the full accessible name of the button ("Change window…"): the visible label is short ("Change…"), while the screen reader and
 * tests see WHAT exactly changes — as before the rework.
 */
export function SettingRow({
  id,
  label,
  help,
  value,
  sub,
  status,
  statusColor,
  statusAttr,
  rowAttr,
  action,
  actionNode,
}: {
  /** `data-setting-row`; also the base of the label id. */
  readonly id: string;
  readonly label: string;
  /** The "?" text — already translated. */
  readonly help: string;
  readonly value: ReactNode;
  readonly sub?: ReactNode;
  readonly status?: string | null | undefined;
  readonly statusColor?: string | undefined;
  /** `data-*` of the status badge (tests and e2e find it by the attribute). */
  readonly statusAttr?: Record<string, string> | undefined;
  /** `data-*` of the row root (mode, state) — as the former sections had. */
  readonly rowAttr?: Record<string, string> | undefined;
  /** A ready action (a button with its own dialog, like the policy manager) instead of `action`. */
  readonly actionNode?: ReactNode;
  readonly action?:
    | {
        readonly label?: string | undefined;
        readonly name: string;
        readonly onClick: () => void;
        readonly loading?: boolean | undefined;
        readonly disabled?: boolean | undefined;
      }
    | null
    | undefined;
}): JSX.Element {
  return (
    <div className="ecr-srow" data-setting-row={id} data-settings-action={action || actionNode ? id : undefined} {...rowAttr}>
      <div className="ecr-srow-label">
        <Text component="span" size="sm" fw={500}>
          {label}
        </Text>
        <Hint label={help}>
          <ActionIcon
            variant="subtle"
            color="gray"
            size="sm"
            className="ecr-srow-help"
            aria-label={t('projects.general.about', { name: label })}
          >
            <HelpIcon />
          </ActionIcon>
        </Hint>
      </div>
      <div className="ecr-srow-value">
        <Text size="sm" component="div">
          {value}
        </Text>
        {sub ? <span className="ecr-srow-sub">{sub}</span> : null}
      </div>
      <div className="ecr-srow-status">
        {status ? (
          <Badge
            variant={statusColor === undefined ? 'light' : 'outline'}
            {...(statusColor === undefined ? {} : { color: statusColor })}
            {...statusAttr}
          >
            {status}
          </Badge>
        ) : null}
      </div>
      <div className="ecr-srow-act">
        {actionNode ?? null}
        {action ? (
          <Button
            variant="default"
            aria-label={action.name}
            {...(action.loading === undefined ? {} : { loading: action.loading })}
            {...(action.disabled === undefined ? {} : { disabled: action.disabled })}
            onClick={action.onClick}
          >
            {action.label ?? t('projects.general.change')}
          </Button>
        ) : null}
      </div>
    </div>
  );
}
