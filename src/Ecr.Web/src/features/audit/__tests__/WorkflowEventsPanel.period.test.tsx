import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import { WorkflowEventsPanel } from '@/features/audit/WorkflowEventsPanel';
import { formatPeriodKey } from '@/shared/format';
import { servePages, showPanel, SlowEnvTimeout } from './panels.infinite.helpers';

/**
 * doc-flow-ui-polish AC-7 (audit in human language): the approval event period — «January 2026», not `202601`.
 * ⛔ Red without the fix: the cell printed the raw number `periodKey`.
 */
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('WorkflowEventsPanel: період людською мовою (AC-7)', () => {
  it(
    'період події — назва місяця, число лишається в підказці',
    async () => {
      const first = {
        changedAt: '2026-01-05T10:00:00Z',
        action: 'Submit',
        fromStatus: 'Draft',
        toStatus: 'Submitted',
        comment: null,
        changedByUserId: 41,
        changedByDisplayName: 'Boss',
        documentId: 7,
        documentBusinessKey: 'DOC-7',
        sheetDefId: 2,
        sheetCode: 'S2',
        periodKey: 202601,
        stepOrdinal: null,
      };
      servePages('/api/v1/audit/workflow', first, first);
      showPanel(<WorkflowEventsPanel from="2026-01-01" to="2026-01-31" />, '/admin/audit?view=workflow');

      await screen.findByText(/DOC-7/, {}, { timeout: SlowEnvTimeout });

      const label = formatPeriodKey(202601);
      expect(label.length).toBeGreaterThan(0);
      const cell = screen.getByText(label);
      expect(cell.textContent).not.toBe('202601');
      expect(cell.getAttribute('title')).toBe('202601');
    },
    SlowEnvTimeout,
  );
});
