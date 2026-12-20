import { useMemo, useState, type JSX } from 'react';
import { Anchor, Button, Checkbox, Select, Text, Title } from '@mantine/core';
import { formatNumber } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { PermitsPaths } from '../../shell/permitPaths';
import type { AirPreview, MissingReference, OwnerReplace } from '../airTypes';
import { useNaeTree } from '../useAirLimits';
import {
  applyGate,
  fileErrorIssues,
  isMissingNaeFinding,
  NaeReferenceKind,
  resolutionKey,
  UnsetResolution,
  unresolved,
  warningIssues,
  type ImportDraft,
  type Resolution,
  type ResolutionChoice,
} from './importModel';
import { fieldLabel, type ColumnNames } from './fieldLabels';
import { IssuesTable } from './IssuesTable';
import { nodeOptions } from './naeNodes';
import { RowChangesPanel } from './RowChangesPanel';

export interface PreviewStepProps {
  readonly preview: AirPreview;
  readonly draft: ImportDraft;
  readonly onDraft: (patch: Partial<ImportDraft>) => void;
  /** Parameters changed after the preview: cannot apply until it is repeated. */
  readonly stale: boolean;
  readonly onRerun: () => void;
  readonly rerunning: boolean;
  readonly onApply: () => void;
  readonly applying: boolean;
  readonly mayApply: boolean;
  /** Names of the AIR type columns: readable field names in the findings. */
  readonly columnNames?: ColumnNames;
}

function ownerLine(owner: OwnerReplace): string {
  return t('permits.air.import.replace.owner', {
    label: owner.label ?? owner.ownerKey,
    parents: formatNumber(owner.parents),
    rows: formatNumber(owner.children),
  });
}

/**
 * The tree has no node a missing code could be created under: say where to make them (the NAE structure page, in a new tab —
 * the wizard and its file stay as they are; `useNaeTree` re-reads the tree when the user comes back to this tab).
 */
function NoNodesHint(): JSX.Element {
  return (
    <Text size="sm" role="status" data-testid="air-no-nodes-hint">
      {t('permits.air.import.missing.noNodesHint')}{' '}
      <Anchor href={PermitsPaths.nae} target="_blank" rel="noopener noreferrer" size="sm">
        {t('permits.air.import.missing.noNodesLink')}
      </Anchor>
    </Text>
  );
}

/** Nothing in the file differs from what the permit already holds: no new, changed or removed source, no code to resolve. */
export function nothingToChange(preview: AirPreview): boolean {
  const { diff } = preview.preview;

  return diff.newParents === 0 && diff.changedParents === 0 && diff.removedParents === 0 && preview.preview.missing.length === 0;
}

function MissingTable({
  missing,
  draft,
  onDraft,
}: {
  readonly missing: readonly MissingReference[];
  readonly draft: ImportDraft;
  readonly onDraft: (patch: Partial<ImportDraft>) => void;
}): JSX.Element {
  const tree = useNaeTree(missing.length > 0);
  const options = useMemo(() => nodeOptions(tree.data?.nodes ?? []), [tree.data]);
  const open = unresolved(missing, draft.resolutions);
  // Only once the tree is read: while it loads (or failed — the alert says so) an empty list means nothing.
  const noNodes = tree.isSuccess && options.length === 0;
  const openNae = open.filter((item) => item.kind === NaeReferenceKind);
  const [bulkUnder, setBulkUnder] = useState<string | null>(null);

  const set = (item: MissingReference, resolution: Resolution): void =>
    onDraft({ resolutions: { ...draft.resolutions, [resolutionKey(item)]: resolution } });

  const setAll = (resolution: Resolution, items: readonly MissingReference[] = open): void => {
    const next = { ...draft.resolutions };
    for (const item of items) next[resolutionKey(item)] = resolution;
    onDraft({ resolutions: next });
  };

  const choices: { value: ResolutionChoice; label: string }[] = [
    { value: 'unset', label: t('permits.air.import.missing.choose') },
    { value: 'create', label: t('permits.air.import.missing.create') },
    { value: 'skip', label: t('permits.air.import.missing.skip') },
  ];

  return (
    // Pass 2 (07.11): a WARNING group, not file errors — the codes are resolved right here (create under a node / skip) and the
    // preview is run again; Apply stays blocked until every code is decided (`applyGate` «unresolved»).
    <section className="pi-panel" aria-labelledby="pi-missing-title" data-testid="air-missing-group">
      <Title order={2} size="h4" id="pi-missing-title">
        {t('permits.air.import.missing.title', { count: formatNumber(missing.length) })}
      </Title>
      <Banner tone="warning" text={t('permits.air.import.missing.warning')} />
      <Text size="sm" c="dimmed">
        {t('permits.air.import.missing.hint')}
      </Text>
      {tree.isError && <ErrorAlert error={tree.error} onRetry={() => void tree.refetch()} />}
      {noNodes && <NoNodesHint />}
      {open.length > 0 && (
        <div className="pi-toolbar">
          {openNae.length > 0 && (
            <div className="pi-inline">
              <Select
                label={t('permits.air.import.missing.createAllUnder')}
                placeholder={t('permits.air.import.missing.under')}
                data={options as { value: string; label: string }[]}
                searchable
                nothingFoundMessage={t('permits.air.import.missing.noNodes')}
                value={bulkUnder}
                onChange={setBulkUnder}
              />
              <Button
                variant="default"
                disabled={bulkUnder === null}
                onClick={() => bulkUnder !== null && setAll({ choice: 'create', createUnder: bulkUnder }, openNae)}
              >
                {t('permits.air.import.missing.createAll', { count: formatNumber(openNae.length) })}
              </Button>
            </div>
          )}
          <Button variant="default" onClick={() => setAll({ choice: 'skip', createUnder: '' })}>
            {t('permits.air.import.missing.skipAll', { count: formatNumber(open.length) })}
          </Button>
        </div>
      )}
      <div className="pa-scroll" role="region" aria-label={t('permits.air.import.missing.aria')} tabIndex={0}>
        <table className="pi-table">
          <thead>
            <tr>
              <th scope="col">{t('permits.air.import.missing.code')}</th>
              <th scope="col" className="pa-num">
                {t('permits.air.import.issues.row')}
              </th>
              <th scope="col">{t('permits.air.import.missing.group')}</th>
              <th scope="col">{t('permits.air.import.missing.action')}</th>
            </tr>
          </thead>
          <tbody>
            {missing.map((item) => {
              const resolution = draft.resolutions[resolutionKey(item)] ?? UnsetResolution;

              return (
                <tr key={resolutionKey(item)}>
                  <th scope="row" className="pa-code">
                    {item.code}
                  </th>
                  <td className="pa-num">{item.row}</td>
                  <td>{item.groupLabel ?? '—'}</td>
                  <td>
                    <div className="pi-grid">
                      <Select
                        aria-label={t('permits.air.import.missing.actionFor', { code: item.code })}
                        data={choices}
                        allowDeselect={false}
                        value={resolution.choice}
                        onChange={(value) =>
                          set(item, {
                            choice: value === 'create' || value === 'skip' ? value : 'unset',
                            createUnder: resolution.createUnder,
                          })
                        }
                      />
                      {resolution.choice === 'create' && (
                        <Select
                          aria-label={t('permits.air.import.missing.underFor', { code: item.code })}
                          placeholder={t('permits.air.import.missing.under')}
                          data={options as { value: string; label: string }[]}
                          searchable
                          nothingFoundMessage={t('permits.air.import.missing.noNodes')}
                          value={resolution.createUnder === '' ? null : resolution.createUnder}
                          onChange={(value) => set(item, { choice: 'create', createUnder: value ?? '' })}
                        />
                      )}
                    </div>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
    </section>
  );
}

function ReplacePanel({
  preview,
  draft,
  onDraft,
}: {
  readonly preview: AirPreview;
  readonly draft: ImportDraft;
  readonly onDraft: (patch: Partial<ImportDraft>) => void;
}): JSX.Element {
  const { replace, diff } = preview.preview;

  return (
    <section className="pi-panel" data-emphasis="true" aria-labelledby="pi-replace-title">
      <Title order={2} size="h4" id="pi-replace-title">
        {t('permits.air.import.replace.title')}
      </Title>
      <Text size="sm" c="dimmed">
        {t('permits.air.import.replace.scope', {
          permit: preview.permitNumber,
          region: preview.region,
          area: preview.area,
        })}
      </Text>
      <div className="pi-row">
        <span>{t('permits.air.import.replace.new')}</span>
        <b>
          {t('permits.air.import.replace.counts', {
            parents: formatNumber(diff.newParents + diff.changedParents + diff.unchangedParents),
            rows: formatNumber(diff.children),
          })}
        </b>
      </div>
      <div className="pi-row">
        <span>{t('permits.air.import.replace.thisOwner')}</span>
        <b>
          {t('permits.air.import.replace.counts', {
            parents: formatNumber(replace.thisOwner.parents),
            rows: formatNumber(replace.thisOwner.children),
          })}
        </b>
      </div>
      <dl className="pi-diff" aria-label={t('permits.air.import.diff.aria')}>
        <div className="pi-row">
          <dt>{t('permits.air.import.diff.new')}</dt>
          <dd>{formatNumber(diff.newParents)}</dd>
        </div>
        <div className="pi-row">
          <dt>{t('permits.air.import.diff.changed')}</dt>
          <dd>{formatNumber(diff.changedParents)}</dd>
        </div>
        <div className="pi-row">
          <dt>{t('permits.air.import.diff.unchanged')}</dt>
          <dd>{formatNumber(diff.unchangedParents)}</dd>
        </div>
        <div className="pi-row">
          <dt>{t('permits.air.import.diff.removed')}</dt>
          <dd>{formatNumber(diff.removedParents)}</dd>
        </div>
        <div className="pi-row">
          <dt>{t('permits.air.import.diff.skipped')}</dt>
          <dd>{formatNumber(diff.skippedParents)}</dd>
        </div>
      </dl>
      {nothingToChange(preview) && (
        <Banner tone="info" testId="air-nothing-changes" text={t('permits.air.import.replace.nothing')} />
      )}
      {replace.confirmationRequired && (
        <div role="group" aria-labelledby="pi-others-title" className="pi-others">
          <Text id="pi-others-title" fw={600} c="orange.8">
            {t('permits.air.import.replace.others')}
          </Text>
          <ul>
            {replace.otherOwners.map((owner) => (
              <li key={owner.ownerKey}>{ownerLine(owner)}</li>
            ))}
          </ul>
          <Checkbox
            label={t('permits.air.import.replace.confirm')}
            checked={draft.confirmedReplace}
            onChange={(event) => onDraft({ confirmedReplace: event.currentTarget.checked })}
          />
        </div>
      )}
    </section>
  );
}

const ReasonText = {
  errors: () => t('permits.air.import.gate.errors'),
  unresolved: () => t('permits.air.import.gate.unresolved'),
  confirm: () => t('permits.air.import.gate.confirm'),
  stale: () => t('permits.air.import.gate.stale'),
} as const;

/**
 * Step 3: import preview into a permit. Counters, findings (errors block, warnings do not), missing NAE with the
 * decision "create under node / skip", replacement scope (rows of OTHER permits — only with explicit confirmation) and
 * "Apply import (all or nothing)". Only a fresh preview can be applied: the plan fingerprint goes into `apply`.
 */
export function PreviewStep(props: PreviewStepProps): JSX.Element {
  const { preview, draft, onDraft, stale, onRerun, rerunning, onApply, applying, mayApply } = props;
  const body = preview.preview;
  const gate = applyGate(preview, draft, stale);
  // Missing NAE are counted and listed in their own warning group, not as file errors (pass 2, 07.11).
  const errors = fileErrorIssues(body.issues);
  const warnings = warningIssues(body.issues);
  const findings = body.issues.filter((issue) => !isMissingNaeFinding(issue));

  return (
    <div className="pi-page">
      {stale && (
        <Banner
          tone="warning"
          title={t('permits.air.import.stale.title')}
          text={t('permits.air.import.stale.text')}
        />
      )}
      {!preview.scopeInNaeTree && (
        <Banner tone="warning" title={t('permits.air.import.scope.notInTreeTitle')} text={t('permits.air.import.scope.notInTreeText')} />
      )}
      {(preview.unsavedFields ?? []).length > 0 && (
        <Banner
          tone="warning"
          testId="air-unsaved-fields"
          title={t('permits.air.import.unsaved.title')}
          text={t('permits.air.import.unsaved.text', {
            fields: (preview.unsavedFields ?? []).map((name) => fieldLabel(name, props.columnNames)).join(', '),
          })}
        />
      )}
      <div className="pi-stats">
        <div className="pi-stat">
          {t('permits.air.import.stats.parents')}
          <b>{formatNumber(body.stats.parents)}</b>
        </div>
        <div className="pi-stat">
          {t('permits.air.import.stats.missing')}
          <b>{formatNumber(body.missing.length)}</b>
        </div>
        <div className="pi-stat">
          {t('permits.air.import.stats.children')}
          <b>{formatNumber(body.stats.children)}</b>
        </div>
        <div className="pi-stat">
          {t('permits.air.import.stats.errors')}
          <b>{formatNumber(errors.length)}</b>
        </div>
        <div className="pi-stat">
          {t('permits.air.import.stats.warnings')}
          <b>{formatNumber(warnings.length)}</b>
        </div>
      </div>
      <div className="pi-split">
        <div className="pi-page">
          {body.missing.length > 0 && <MissingTable missing={body.missing} draft={draft} onDraft={onDraft} />}
          <section aria-labelledby="pi-issues-title" className="pi-page">
            <Title order={2} size="h4" id="pi-issues-title">
              {t('permits.air.import.issues.title')}
            </Title>
            <IssuesTable issues={findings} dropped={body.droppedIssues} columnNames={props.columnNames} />
          </section>
        </div>
        <div className="pi-page">
          <ReplacePanel preview={preview} draft={draft} onDraft={onDraft} />
          {!gate.allowed && (
            <ul className="pi-reasons" aria-label={t('permits.air.import.gate.aria')}>
              {gate.reasons.map((reason) => (
                <li key={reason}>{ReasonText[reason]()}</li>
              ))}
            </ul>
          )}
          <div className="pi-actions">
            {stale && (
              <Button variant="default" loading={rerunning} onClick={onRerun}>
                {t('permits.air.import.rerun')}
              </Button>
            )}
            <Button
              // Nothing to change: Apply stays available (it would only confirm the same rows) but stops being the main action.
              variant={nothingToChange(preview) ? 'default' : 'filled'}
              disabled={!gate.allowed || !mayApply}
              loading={applying}
              onClick={onApply}
            >
              {t('permits.air.import.apply')}
            </Button>
          </div>
        </div>
      </div>
      <RowChangesPanel preview={preview} columnNames={props.columnNames} />
    </div>
  );
}
