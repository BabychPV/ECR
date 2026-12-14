import { lazy, Suspense, useCallback, useState, type JSX } from 'react';
import { Skeleton, Tabs } from '@mantine/core';
import { routes } from '@/app/routes';
import type { CalcSubject, CalcSubjectStream } from '@/features/calcSubjects/api';
import { StreamPipeline, type StreamTab } from '@/features/calcSubjects/StreamPipeline';
import { t } from '@/shared/i18n';

/**
 * Екран потоку в шторці — окремий чанк разом із редактором і періодами: у вагу МАРШРУТУ динамічні чанки не входять
 * (бюджет `D-132`, 250 КБ gzip), а список потоків не потребує ні ланцюга, ні редактора.
 */
const StreamEditor = lazy(async () => ({ default: (await import('@/features/calcSubjects/StreamEditor')).StreamEditor }));
const StreamInputs = lazy(async () => ({ default: (await import('@/features/integration/piWizard/StreamInputs')).StreamInputs }));
const CalcSubjectPanel = lazy(async () => ({ default: (await import('@/features/calcSubjects/CalcSubjectPanel')).CalcSubjectPanel }));

function Fallback(): JSX.Element {
  return <Skeleton h={240} />;
}

/** Чернетки редактора за ключем шторки; живуть над шторкою, тож закриття шторки їх не губить. */
export interface DraftApi {
  readonly drafts: Readonly<Record<string, CalcSubjectStream>>;
  readonly setDraft: (key: string, draft: CalcSubjectStream | null) => void;
  /** Виконує дію; якщо чернетка `key` незбережена — спершу питає «Відкинути зміни?». */
  readonly guard: (key: string, action: () => void) => void;
}

/** Екран одного потоку: ланцюг стану, періоди з діями і рядками, налаштування. */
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
  /** ✎ project-window (§7.6): право повертати погоджений місяць у роботу. */
  readonly canReopen?: boolean;
  /** ✎ SRC-4: запис і синк потоку — `Integration.Manage` і `Calculation.ManageSourceBinding`. */
  readonly canWrite: boolean;
  readonly drafts: DraftApi;
}): JSX.Element {
  const [tab, setTab] = useState<StreamTab>('chain');
  const key = panelKey;
  const onDraftChange = useCallback((d: CalcSubjectStream | null) => drafts.setDraft(key, d), [drafts, key]);
  // ⛔ Із вкладки «Налаштування» з незбереженими змінами виходять лише після підтвердження.
  const go = (next: StreamTab): void => (tab === 'settings' && next !== 'settings' ? drafts.guard(key, () => setTab(next)) : setTab(next));
  return (
    <>
      {/* ✎ integ-pi-wizard-6 (макет 11.12, екран 7): входи потоку з PI і «+ Add input from PI». */}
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
