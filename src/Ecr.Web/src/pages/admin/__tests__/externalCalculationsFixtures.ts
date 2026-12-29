import { vi } from 'vitest';
import { Catalog } from '@/test/__tests__/a11yFixtures';

/** Invented data and a network stub for the "External calculations" screen (shared by vitest and a11y). */
export const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' } });

export const Subject = { id: 7, code: 'TEST_STREAM_A', name: 'Test stream A', methodologyId: 3, methodologyCode: 'TEST_METHOD', dataSourceCode: 'TEST_SRC', grain: 'Event', isActive: true };

export const Stream = {
  id: 7,
  code: 'TEST_STREAM_A',
  name: 'Test stream A',
  dataSourceId: 2,
  sourceEntityId: 5,
  methodologyId: 3,
  grain: 'Event',
  isActive: true,
  keyColumns: ['Id'],
  eventIdColumn: 'EventId',
  dateColumn: 'StartTime',
  modifiedColumn: 'Modified',
  rangeColumn: null,
  permitFormColumn: null,
  permitTypeCode: null,
  permitRules: [],
  projects: [],
  rowMethodologies: [],
  scheduleCron: '0 3 * * *',
  slots: [],
  unpackKind: 'None',
  unpackColumnPattern: null,
  unpackSeparator: null,
  unpackDropWithoutSeparator: false,
  unpackKeySlots: null,
  viewColumns: [],
};

const step = (name: string, count: number, label: string | null = null, message: string | null = null) => ({ step: name, count, label, message });
export const Healthy = { subjectId: 7, steps: [step('source', 12, 'Succeeded'), step('stored', 12), step('project', 12, 'P-1'), step('outsideProjects', 0), step('deletesSkipped', 0), step('slotsDropped', 0), step('approvedConflicts', 0), step('openPeriods', 1), step('calculatedPeriods', 1), step('approvedPeriods', 0), step('rejectedRows', 0), step('results', 24)] };
export const Empty = { subjectId: 7, steps: [step('source', 0, 'Succeeded'), step('stored', 0), step('results', 0)] };

const Open = { periodKey: 209703, status: 'Open', lastRunId: 41, sourceRows: 2, resultRows: 4, calculatedAt: '2097-04-02T08:00:00Z', approvedAt: null, compositionChanged: false };
const Approved = { ...Open, periodKey: 209702, status: 'Approved', lastRunId: 40, approvedAt: '2097-03-05T08:00:00Z' };

export interface Options {
  pipeline?: unknown;
  notStream?: boolean;
  /** The server returns 200 with an empty chain (a calculation without a stream), and sync-state/stream returns 404. */
  emptyChain?: boolean;
  streamOverride?: Record<string, unknown>;
  putResponse?: Response;
  /** How many distinct rows to return in the period results (by default — one ROW-1 with two outputs). */
  resultRows?: number;
}

export function serve(options: Options = {}): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
    if (url.endsWith('/api/v1/me')) return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: ['Calculation.View', 'Integration.Manage', 'Calculation.ManageSourceBinding'], simulatedForUserId: null, userId: 1, userName: 'tester' });
    if (url.endsWith('/api/v1/calc-subjects')) return json({ items: [Subject], canRun: true, canApprove: true });
    if (options.notStream === true && (url.endsWith('/calc-subjects/7/pipeline') || url.endsWith('/calc-subjects/7/stream'))) {
      return json({ title: 'Not found', status: 404, errorCode: 'ECR-X' }, 404);
    }
    if (options.emptyChain === true && url.endsWith('/calc-subjects/7/pipeline')) return json({ subjectId: 7, steps: [] });
    if (options.emptyChain === true && (url.endsWith('/calc-subjects/7/sync-state') || url.endsWith('/calc-subjects/7/stream'))) {
      return json({ title: 'Not found', status: 404, errorCode: 'ECR-X' }, 404);
    }
    if (url.endsWith('/calc-subjects/7/pipeline')) return json(options.pipeline ?? Healthy);
    // ✎ project-window: the "year → source project" block in settings reads its own records; there are none here.
    if (url.endsWith('/calc-subjects/7/source-projects')) return json({ calcSubjectId: 7, items: [], canManage: true, minYear: 1900, maxYear: 9999 });
    if (url.endsWith('/calc-subjects/7/sync-state')) return json({ subjectId: 7, lastStatus: 'Succeeded', sourceRows: 12, lastSyncAt: null, lastReconcileAt: null, watermarkModified: null, skippedDeletes: 0, deletedRows: 0, droppedSlots: 0, approvedConflicts: 0, deferredPeriods: [], dirtyPeriods: [], range: [], rangeChanged: false, message: null });
    if (url.endsWith('/calc-subjects/7/sync') && init?.method === 'POST') return json({ jobId: 'job-sync' }, 202);
    if (url.endsWith('/calc-subjects/7/stream') && init?.method === 'PUT') return options.putResponse ?? json({ ...Stream, ...(JSON.parse(String(init.body)) as object) });
    if (url.endsWith('/calc-subjects/7/stream')) return json({ ...Stream, ...(options.streamOverride ?? {}) });
    if (url.endsWith('/calc-subjects/7/periods')) return json([Open, Approved]);
    if (url.includes('/calc-subjects/7/periods/') && url.endsWith('/results')) {
      if (options.resultRows !== undefined) {
        const items = Array.from({ length: options.resultRows }, (_, i) => ({ sourceRowKey: `ROW-${String(i).padStart(5, '0')}`, outputCode: 'CO2', value: '1.5', unitId: 1, unitCode: 't', methodologyVersionId: 5 }));
        return json({ truncated: false, items });
      }
      return json({ truncated: false, items: [{ sourceRowKey: 'ROW-1', outputCode: 'CO2', value: '12.5', unitId: 1, unitCode: 't', methodologyVersionId: 5 }, { sourceRowKey: 'ROW-1', outputCode: 'POWER', value: '1.5', unitId: 2, unitCode: 'kW', methodologyVersionId: 5 }] });
    }
    if (url.includes('/api/v1/jobs/')) return json({ jobId: 'job-sync', state: 'Running', percent: 10, message: null, error: null });
    if (url.endsWith('/api/v1/data-sources')) return json([{ id: 2, code: 'TEST_SRC' }]);
    if (url.endsWith('/api/v1/sources')) return json([{ id: 5, dataSourceId: 2, kind: 'TemplateView', code: 'V1', displayName: 'View one', entityPath: 'v_one' }]);
    if (url.endsWith('/api/v1/methodologies')) return json([{ id: 3, code: 'TEST_METHOD', nameL10n: { values: { en: 'Method' } }, versions: [] }]);
    if (url.includes('/api/v1/projects')) return json({ items: [], nextCursor: null });
    if (url.endsWith('/api/v1/units')) return json([{ id: 2, code: 'kW', dimensionCode: 'Power', dimensionId: 21, symbolL10n: { en: 'kW as named' } }]);
    return json(null);
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

