import { useState, type JSX } from 'react';
import { Alert, Badge, Button, Checkbox, Code, Group, List, Paper, Stack, Text, Title } from '@mantine/core';
import { t } from '@/shared/i18n';
import { TechnicalDetails } from '@/shared/ui/ErrorAlert';
import {
  dependencyStatusText,
  foreignMessageOf,
  issueText,
  ownerKey,
  ownedRegistries,
  reasonText,
  type DependencyChoice,
  type ImportDependency,
  type ImportIssue,
  type UnmetRequirement,
} from './templateImportModel';
import type { TemplateImportReport } from './templatePackageApi';

/*
 * ⛔ All package strings (codes, names, the change list, server explanations) are output as React TEXT — no
 * `dangerouslySetInnerHTML`, no markup parsing. The package is someone else's file: its content is never trusted.
 */

/** A list with a "N more" counter (the server truncates lists to 50). */
function CappedList({
  items,
  total,
  label,
}: {
  readonly items: readonly string[];
  readonly total: number;
  readonly label: string;
}): JSX.Element {
  const more = Math.max(0, total - items.length);

  return (
    <List size="xs" spacing="xs" aria-label={label} listStyleType="none" data-tpl-capped-list="">
      {items.map((item) => (
        <List.Item key={item}>
          <Code>{item}</Code>
        </List.Item>
      ))}
      {more > 0 && (
        <List.Item>
          <Text size="xs" c="dimmed">
            {t('templatePackage.moreItems', { count: more })}
          </Text>
        </List.Item>
      )}
    </List>
  );
}

/** A collapsible list: a toggle button with `aria-expanded`, keyboard operable. */
function Expandable({
  summary,
  children,
}: {
  readonly summary: string;
  readonly children: JSX.Element;
}): JSX.Element {
  const [open, setOpen] = useState(false);

  return (
    <div>
      <Button
        variant="subtle"
        size="xs"
        aria-expanded={open}
        onClick={() => setOpen((value) => !value)}
        data-tpl-expand=""
      >
        {summary}
      </Button>
      {open && children}
    </div>
  );
}

/** A remark row: the localized kind, place and (if needed) the raw server explanation under a disclosure. */
function IssueRow({ issue }: { readonly issue: ImportIssue }): JSX.Element {
  return (
    <List.Item data-tpl-issue={issue.kind}>
      <Text size="sm" component="span">
        {issueText(issue)}
      </Text>
      {issue.location.length > 0 && (
        <>
          {' '}
          <Code>{issue.location}</Code>
        </>
      )}
    </List.Item>
  );
}

function IssueList({
  title,
  issues,
  color,
  testId,
}: {
  readonly title: string;
  readonly issues: readonly ImportIssue[];
  readonly color: 'statusError' | 'statusWarning' | 'gray';
  readonly testId: string;
}): JSX.Element | null {
  if (issues.length === 0) return null;

  return (
    <Alert color={color} variant="light" title={`${title} (${String(issues.length)})`} data-tpl-section={testId}>
      <List size="sm" spacing="xs">
        {issues.map((issue, index) => (
          <IssueRow key={`${issue.kind}|${issue.location}|${String(index)}`} issue={issue} />
        ))}
      </List>
    </Alert>
  );
}

function statusColor(status: string): string {
  switch (status) {
    case 'same':
      return 'statusSuccess';
    case 'missing':
      return 'brand';
    case 'differs':
      return 'statusWarning';
    default:
      return 'statusError';
  }
}

/** The "what will be added" block — a counter and a collapsible list of codes. */
function AdditionsView({ dependency }: { readonly dependency: ImportDependency }): JSX.Element | null {
  const additions = dependency.additions;
  if (additions === null || additions.total === 0) return null;

  return (
    <Stack gap="xs" data-tpl-additions="">
      <Text size="sm">{t('templatePackage.additionsCount', { count: additions.total })}</Text>
      <Expandable summary={t('templatePackage.showList')}>
        <CappedList items={additions.items} total={additions.total} label={t('templatePackage.additionsList')} />
      </Expandable>
    </Stack>
  );
}

/** One dependency: status, template requirements, what will be added, what differs and will not change, the reason. */
function DependencyCard({
  dependency,
  choice,
  checked,
  disabled,
  onToggle,
  nested,
  children,
}: {
  readonly dependency: ImportDependency;
  readonly choice: DependencyChoice | null;
  readonly checked: boolean;
  readonly disabled: boolean;
  readonly onToggle: (choice: DependencyChoice) => void;
  readonly nested?: boolean;
  readonly children?: JSX.Element | null;
}): JSX.Element {
  const reasons = dependency.reasons ?? [];
  const checkboxLabel =
    choice === null
      ? null
      : choice.action === 'create'
        ? t('templatePackage.checkCreate', { code: dependency.code })
        : t('templatePackage.checkExtend', { code: dependency.code });

  return (
    <Paper withBorder p="sm" ml={nested === true ? 'md' : 0} data-tpl-dependency={dependency.code} data-tpl-status={dependency.status}>
      <Stack gap="xs">
        <Group gap="xs" wrap="wrap">
          <Text component="span" fw={600} ff="monospace" size="sm">
            {dependency.code}
          </Text>
          <Badge color={statusColor(dependency.status)} variant="light">
            {dependencyStatusText(dependency.status)}
          </Badge>
          {dependency.required && (
            <Badge color="gray" variant="outline">
              {t('templatePackage.required')}
            </Badge>
          )}
        </Group>

        {choice !== null && checkboxLabel !== null && (
          <Checkbox
            label={checkboxLabel}
            checked={checked}
            disabled={disabled}
            onChange={() => onToggle(choice)}
            data-tpl-choice={choice.key}
          />
        )}

        {dependency.requiredBy.length > 0 && (
          <Expandable summary={t('templatePackage.requiredBy', { count: dependency.requiredBy.length })}>
            <CappedList
              items={dependency.requiredBy}
              total={dependency.requiredBy.length}
              label={t('templatePackage.requiredByList')}
            />
          </Expandable>
        )}

        <AdditionsView dependency={dependency} />

        {dependency.requiredAdditions.length > 0 && (
          <Text size="sm" data-tpl-required-additions="">
            {t('templatePackage.requiredAdditions')}{' '}
            {dependency.requiredAdditions.map((code) => (
              <Code key={code} mr="xs">
                {code}
              </Code>
            ))}
          </Text>
        )}

        {dependency.existingDifferencesTotal > 0 && (
          <Stack gap="xs" data-tpl-differences="">
            <Text size="sm">{t('templatePackage.differencesNotChanged', { count: dependency.existingDifferencesTotal })}</Text>
            <Expandable summary={t('templatePackage.showList')}>
              <CappedList
                items={dependency.existingDifferences}
                total={dependency.existingDifferencesTotal}
                label={t('templatePackage.differencesList')}
              />
            </Expandable>
          </Stack>
        )}

        {reasons.length > 0 && (
          <Stack gap="xs" data-tpl-reason="">
            {reasons.map((reason, index) => {
              const foreign = foreignMessageOf(reason);

              return (
                <div key={`${reason.code}|${String(index)}`} data-tpl-reason-code={reason.code}>
                  <Text size="sm" c="statusError">
                    {reasonText(reason)}
                  </Text>
                  {/* ⚠ Only the text of ANOTHER subsystem (the manual path validator): it is not from the plan catalog and not localized. */}
                  {foreign !== null && <TechnicalDetails label={t('templatePackage.otherSubsystem')}>{foreign}</TechnicalDetails>}
                </div>
              );
            })}
          </Stack>
        )}

        {children}
      </Stack>
    </Paper>
  );
}

/** Publication check remarks on the created draft; incompleteness (`publishBlockersPartial`) is named directly. */
export function PublishBlockersView({ report }: { readonly report: TemplateImportReport }): JSX.Element | null {
  const publishBlockers = report.publishBlockers ?? [];
  if (publishBlockers.length === 0) return null;

  return (
    <Alert color="statusWarning" variant="light" title={`${t('templatePackage.publishBlockers')} (${String(publishBlockers.length)})`} data-tpl-section="publish-blockers">
      <Stack gap="xs">
        <List size="sm" spacing="xs">
          {publishBlockers.map((issue, index) => (
            <IssueRow key={`${issue.kind}|${issue.location}|${String(index)}`} issue={issue} />
          ))}
        </List>
        {report.publishBlockersPartial === true && (
          <Text size="xs" data-tpl-publish-partial="">
            {t('templatePackage.publishBlockersPartial')}
          </Text>
        )}
      </Stack>
    </Alert>
  );
}

/** The import plan report: the template, remarks, the SSRS impact, dependencies with consent flags. */
export function TemplateImportReportView({
  report,
  choices,
  selected,
  unmet,
  busy,
  onToggle,
}: {
  readonly report: TemplateImportReport;
  readonly choices: readonly DependencyChoice[];
  readonly selected: ReadonlySet<string>;
  readonly unmet: readonly UnmetRequirement[];
  readonly busy: boolean;
  readonly onToggle: (choice: DependencyChoice) => void;
}): JSX.Element {
  const plan = report.template;
  const choiceByKey = new Map(choices.map((c) => [c.key, c]));
  const owned = ownedRegistries(report);
  const ssrs = report.ssrsImpact;
  const ssrsSections: readonly (readonly [string, readonly string[]])[] =
    ssrs === null
      ? []
      : [
          [t('templatePackage.ssrs.newColumns'), ssrs.newColumns],
          [t('templatePackage.ssrs.removedColumns'), ssrs.removedColumns],
          [t('templatePackage.ssrs.typeFamilyChanges'), ssrs.typeFamilyChanges],
          [t('templatePackage.ssrs.removedTables'), ssrs.removedTables],
          [t('templatePackage.ssrs.wideTables'), ssrs.wideTables],
        ];
  const ssrsShown = ssrsSections.filter(([, items]) => items.length > 0);

  const renames = report.renames;

  const dependencyCard = (
    dependency: ImportDependency,
    kind: 'registry' | 'permitType' | 'permitGroup',
    nested = false,
  ): JSX.Element => {
    const key = `${kind}:${dependency.code}`;
    const choice = choiceByKey.get(key) ?? null;
    const children = owned.get(ownerKey(`${kind} ${dependency.code}`));

    return (
      <DependencyCard
        key={key}
        dependency={dependency}
        choice={choice}
        checked={selected.has(key)}
        disabled={busy}
        onToggle={onToggle}
        nested={nested}
      >
        {children === undefined || children.length === 0 ? null : (
          <Stack gap="xs" data-tpl-owned="">
            <Text size="xs" c="dimmed">
              {t('templatePackage.ownedRegistries')}
            </Text>
            {children.map((registry) => (
              <DependencyCard
                key={`owned:${registry.code}`}
                dependency={registry}
                choice={null}
                checked={false}
                disabled
                onToggle={onToggle}
                nested
              />
            ))}
          </Stack>
        )}
      </DependencyCard>
    );
  };

  const standaloneRegistries = report.registries.filter((r) => r.ownedBy === undefined || r.ownedBy === null);
  const hasDependencies = standaloneRegistries.length + report.permitTypes.length + report.permitGroups.length > 0;

  // D-588: the package's calculation bindings that will be created (an old server has no such fields — zero).
  const bindingCount = plan.calculationBindings ?? 0;
  const bindingsByMethodology = plan.calculationBindingsByMethodology ?? [];

  return (
    <Stack gap="md" data-tpl-report="">
      {/* What will happen to the template. */}
      <Paper withBorder p="sm" data-tpl-template-plan={plan.mode}>
        <Stack gap="xs">
          <Title order={3} size="h5">
            {t('templatePackage.templateHeading')}
          </Title>
          <Text size="sm">
            {plan.mode === 'new'
              ? t('templatePackage.planNew', { code: plan.code, version: plan.version })
              : t('templatePackage.planNewVersion', { code: plan.code, version: plan.version })}
          </Text>
          {plan.requestedVersion !== null && (
            <Text size="sm" data-tpl-version-renamed="">
              {t('templatePackage.versionRenamed', { from: plan.requestedVersion, to: plan.version })}
            </Text>
          )}
          <Text size="xs" c="dimmed">
            {t('templatePackage.planCounts', {
              sheets: plan.sheets,
              tables: plan.tables,
              columns: plan.columns,
              rows: plan.rows,
              formulas: plan.formulas,
            })}
          </Text>
          {bindingCount > 0 && (
            <Text size="xs" c="dimmed" data-tpl-bindings={bindingCount}>
              {t('templatePackage.planBindings', {
                count: bindingCount,
                inactive: bindingsByMethodology.reduce((sum, m) => sum + m.inactive, 0),
              })}
            </Text>
          )}
          {bindingsByMethodology.length > 0 && (
            <Expandable summary={t('templatePackage.planBindingsByMethodology')}>
              <List size="xs" listStyleType="none" aria-label={t('templatePackage.planBindingsByMethodology')}>
                {bindingsByMethodology.map((m) => (
                  <List.Item key={m.methodology}>
                    {t('templatePackage.planBindingsItem', { methodology: m.methodology, count: m.count, inactive: m.inactive })}
                  </List.Item>
                ))}
              </List>
            </Expandable>
          )}
          {renames.length > 0 && (
            <Expandable summary={t('templatePackage.renames', { count: renames.length })}>
              <List size="xs" listStyleType="none" aria-label={t('templatePackage.renamesList')}>
                {renames.map((rename) => (
                  <List.Item key={`${rename.kind}|${rename.from}`}>
                    <Code>{rename.from}</Code> {'→'} <Code>{rename.to}</Code>
                  </List.Item>
                ))}
              </List>
            </Expandable>
          )}
        </Stack>
      </Paper>

      <IssueList title={t('templatePackage.blockers')} issues={report.blockers} color="statusError" testId="blockers" />

      {(report.missingPermissions ?? []).length > 0 && (
        <Alert color="statusError" variant="light" title={t('templatePackage.missingPermissions')} data-tpl-section="missing-permissions">
          <List size="sm">
            {(report.missingPermissions ?? []).map((permission) => (
              <List.Item key={permission}>
                <Code>{permission}</Code>
              </List.Item>
            ))}
          </List>
        </Alert>
      )}

      <IssueList title={t('templatePackage.warnings')} issues={report.warnings} color="statusWarning" testId="warnings" />

      {/* The impact on SSRS reports. */}
      {ssrs !== null && (
        <Paper withBorder p="sm" data-tpl-section="ssrs">
          <Stack gap="xs">
            <Title order={3} size="h5">
              {t('templatePackage.ssrs.heading')}
            </Title>
            <Text size="xs" c="dimmed">
              {t('templatePackage.ssrs.note')}
            </Text>
            {ssrsShown.length === 0 ? (
              <Text size="sm">{t('templatePackage.ssrs.none')}</Text>
            ) : (
              ssrsShown.map(([label, items]) => (
                <div key={label}>
                  <Text size="sm" fw={500}>
                    {label} ({items.length})
                  </Text>
                  <Expandable summary={t('templatePackage.showList')}>
                    <CappedList items={items} total={items.length} label={label} />
                  </Expandable>
                </div>
              ))
            )}
          </Stack>
        </Paper>
      )}

      <PublishBlockersView report={report} />

      {/* Dependencies. */}
      <Stack gap="xs" data-tpl-section="dependencies">
        <Title order={3} size="h5">
          {t('templatePackage.dependencies')}
        </Title>
        <Text size="xs" c="dimmed">
          {t('templatePackage.nothingPreChecked')}
        </Text>

        {unmet.length > 0 && (
          <Alert color="statusError" variant="light" title={t('templatePackage.unmetTitle')} data-tpl-unmet="" role="status">
            <List size="sm" spacing="xs">
              {unmet.map((item) => (
                <List.Item key={item.choice.key}>
                  <Code>{item.choice.code}</Code>
                  {item.requiredAdditions.length > 0 && (
                    <>
                      {' '}
                      {t('templatePackage.unmetMissing')}{' '}
                      {item.requiredAdditions.map((code) => (
                        <Code key={code} mr="xs">
                          {code}
                        </Code>
                      ))}
                    </>
                  )}
                  {item.requiredBy.length > 0 && (
                    <CappedList
                      items={item.requiredBy}
                      total={item.requiredBy.length}
                      label={t('templatePackage.requiredByList')}
                    />
                  )}
                </List.Item>
              ))}
            </List>
          </Alert>
        )}

        {!hasDependencies && <Text size="sm">{t('templatePackage.noDependencies')}</Text>}

        {standaloneRegistries.length > 0 && (
          <Stack gap="xs" role="group" aria-label={t('templatePackage.registries')}>
            <Text fw={500} size="sm">
              {t('templatePackage.registries')}
            </Text>
            {standaloneRegistries.map((d) => dependencyCard(d, 'registry'))}
          </Stack>
        )}
        {report.permitTypes.length > 0 && (
          <Stack gap="xs" role="group" aria-label={t('templatePackage.permitTypes')}>
            <Text fw={500} size="sm">
              {t('templatePackage.permitTypes')}
            </Text>
            {report.permitTypes.map((d) => dependencyCard(d, 'permitType'))}
          </Stack>
        )}
        {report.permitGroups.length > 0 && (
          <Stack gap="xs" role="group" aria-label={t('templatePackage.permitGroups')}>
            <Text fw={500} size="sm">
              {t('templatePackage.permitGroups')}
            </Text>
            {report.permitGroups.map((d) => dependencyCard(d, 'permitGroup'))}
          </Stack>
        )}
      </Stack>
    </Stack>
  );
}
