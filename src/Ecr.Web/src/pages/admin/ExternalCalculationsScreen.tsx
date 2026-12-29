import { Suspense, useCallback, useState, type JSX } from 'react';
import { Skeleton, Tabs } from '@mantine/core';
import { routes } from '@/app/routes';
import type { CalcSubject, CalcSubjectStream } from '@/features/calcSubjects/api';
import { StreamPipeline, type StreamTab } from '@/features/calcSubjects/StreamPipeline';
import { t } from '@/shared/i18n';
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * The flow screen in the drawer is a separate chunk together with the editor and periods: dynamic chunks do not count toward the ROUTE weight
 * (budget `D-132`, 250 KB gzip), and the flow list needs neither the chain nor the editor.
 */
const StreamEditor = lazyPart(async () => ({ default: (await import('@/features/calcSubjects/StreamEditor')).StreamEditor }));
const StreamInputs = lazyPart(async () => ({ default: (await import('@/features/integration/piWizard/StreamInputs')).StreamInputs }));
const CalcSubjectPanel = lazyPart(async () => ({ default: (await import('@/features/calcSubjects/CalcSubjectPanel')).CalcSubjectPanel }));

function Fallback(): JSX.Element {
  return <Skeleton h={240} />;
}

/** Editor drafts by drawer key; they live above the drawer, so closing the drawer does not lose them. */
export interface DraftApi {
  readonly drafts: Readonly<Record<string, CalcSubjectStream>>;
  readonly setDraft: (key: string, draft: CalcSubjectStream | null) => void;
  /** Runs the action; if the draft `key` is unsaved — first asks «Discard changes?». */
  readonly guard: (key: string, action: () => void) => void;
}

/** Screen of one flow: state chain, periods with actions and rows, settings. */
export function StreamScreen({
  subject,
  panelKey,
  canRun,
  canApprove,
  canReopen = false,
  canWrite,
  drafts,
}: {
  readonly subject: CalcSubject;
  readonly panelKey: string;
  readonly canRun: boolean;
  readonly canApprove: boolean;
  /** ✎ project-window (§7.6): the right to return an approved month to work. */
  readonly canReopen?: boolean;
  /** ✎ SRC-4: writing and syncing a flow — `Integration.Manage` and `Calculation.ManageSourceBinding`. */
  readonly canWrite: boolean;
  readonly drafts: DraftApi;
}): JSX.Element {
  const [tab, setTab] = useState<StreamTab>('chain');
  const key = panelKey;
  const onDraftChange = useCallback((d: CalcSubjectStream | null) => drafts.setDraft(key, d), [drafts, key]);
  // ⛔ From the «Settings» tab with unsaved changes one leaves only after confirmation.
  const go = (next: StreamTab): void => (tab === 'settings' && next !== 'settings' ? drafts.guard(key, () => setTab(next)) : setTab(next));
  return (
    <>
      {/* ✎ integ-pi-wizard-6 (mockup 11.12, screen 7): flow inputs from PI and «+ Add input from PI». */}
      <Suspense fallback={null}>
        <StreamInputs subject={subject} />
      </Suspense>
      <Tabs value={tab} onChange={(v) => go((v ?? 'chain') as StreamTab)} keepMounted={false} data-testid="extcalc-screen">
        <Tabs.List mb="md">
          <Tabs.Tab value="chain">{t('extcalc.tab.chain')}</Tabs.Tab>
          <Tabs.Tab value="periods">{t('extcalc.tab.periods')}</Tabs.Tab>
          <Tabs.Tab value="settings">{t('extcalc.tab.settings')}</Tabs.Tab>
        </Tabs.List>
        <Tabs.Panel value="chain">
          <StreamPipeline subjectId={subject.id} canSync={canWrite} onOpen={go} />
        </Tabs.Panel>
        <Tabs.Panel value="periods">
          <Suspense fallback={<Fallback />}>
            <CalcSubjectPanel
              subject={subject}
              canRun={canRun}
              canApprove={canApprove}
              canReopen={canReopen}
              reportDatasetsPath={routes.adminReportDatasets.path}
            />
          </Suspense>
        </Tabs.Panel>
        <Tabs.Panel value="settings">
          <Suspense fallback={<Fallback />}>
            <StreamEditor
              streamId={subject.id}
              subjectName={subject.name}
              onSaved={() => undefined}
              draft={drafts.drafts[key]}
              onDraftChange={onDraftChange}
              canSave={canWrite}
            />
          </Suspense>
        </Tabs.Panel>
      </Tabs>
    </>
  );
}
