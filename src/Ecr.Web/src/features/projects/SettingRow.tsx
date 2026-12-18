import type { JSX, ReactNode } from 'react';
import { ActionIcon, Badge, Button, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import './settingsList.css';

/**
 * ✎ project-general-ui (макет `docs/design/hybrid/project-settings`, людина 18.12: «ти понапихував все і не слідував
 * мокапу»): група вкладки General — заголовок і рядки «налаштування». Без жодного рядка групу не малюють.
 */
export function SettingsGroup({
  id,
  title,
  children,
}: {
  /** Ідентифікатор групи: `data-settings-group` і основа id заголовка. */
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

/** Кружок із питанням (14 px, `currentColor`): без нових залежностей — іконки застосунку малюються вбудованим SVG. */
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
 * Рядок налаштування: підпис з «?» (пояснення — не на сторінці), значення, короткий статус і одна дія. Довге пояснення
 * дії живе у діалозі, який дія відкриває.
 *
 * ⚠ `actionName` — повна доступна назва кнопки («Change window…»): видимий підпис короткий («Change…»), а читалка й
 * тести бачать, ЩО саме змінюється — як було до переробки.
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
  /** `data-setting-row`; також основа id підпису. */
  readonly id: string;
  readonly label: string;
  /** Текст «?» — уже перекладений. */
  readonly help: string;
  readonly value: ReactNode;
  readonly sub?: ReactNode;
  readonly status?: string | null | undefined;
  readonly statusColor?: string | undefined;
  /** `data-*` бейджа статусу (тести й e2e знаходять його за атрибутом). */
  readonly statusAttr?: Record<string, string> | undefined;
  /** `data-*` кореня рядка (режим, стан) — як мали колишні розділи. */
  readonly rowAttr?: Record<string, string> | undefined;
  /** Готова дія (кнопка з власним діалогом, як менеджер політик) замість `action`. */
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
            radius="xl"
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
