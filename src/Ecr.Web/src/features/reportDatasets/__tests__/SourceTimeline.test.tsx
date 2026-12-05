import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { TestProviders } from '@/test/render';
import { emptySpec, newSource, type DatasetSpec } from '../draftModel';
import { SourceTimeline } from '../SourceTimeline';
import { monthAtShare, monthIndex, timelineLayout, yearMonthAt } from '../timelineLayout';

afterEach(cleanup);

function spec(): DatasetSpec {
  const ref = { templateCode: 'Land', sheetCode: 'Water', tableCode: 'Intake', shape: 'Wide' as const };
  return {
    ...emptySpec('WaterIntake', { en: 'Water intake' }),
    sources: [
      { ...newSource(ref), fromYearMonth: 202401, toYearMonth: 202412 },
      { ...newSource({ ...ref, tableCode: 'Intake2' }), fromYearMonth: 202501, toYearMonth: 202512 },
    ],
  };
}

describe('SourceTimeline', () => {
  it('місце на осі переводиться в місяць і назад', () => {
    expect(yearMonthAt(monthIndex(202607))).toBe(202607);
    expect(yearMonthAt(monthIndex(202612) + 1)).toBe(202701);

    const layout = timelineLayout(spec());
    expect(layout?.span).toBe(24);
    const axis = { first: layout?.first ?? 0, span: layout?.span ?? 0 };
    expect(yearMonthAt(monthAtShare(axis, 0.5))).toBe(202501);
    expect(yearMonthAt(monthAtShare(axis, -1))).toBe(202401);
  });

  it('зафіксована вісь не стискається, коли межа посунулась', () => {
    const start = timelineLayout(spec());
    const axis = { first: start?.first ?? 0, span: start?.span ?? 0 };
    const moved: DatasetSpec = { ...spec(), sources: spec().sources.map((source, index) => (index === 1 ? { ...source, toYearMonth: 202506 } : source)) };

    expect(timelineLayout(moved)?.span).toBe(18);
    const frozen = timelineLayout(moved, axis);
    expect(frozen?.span).toBe(24);
    expect(frozen?.bars[1]?.width).toBe(6 / 24);
  });

  it('клік по відрізку виділяє джерело', () => {
    const onPick = vi.fn();
    render(
      <TestProviders>
        <SourceTimeline spec={spec()} issues={[]} readOnly={false} picked={2} onPick={onPick} onBoundary={vi.fn()} />
      </TestProviders>,
    );

    const first = screen.getByRole('button', { name: '1. Land.Intake: 2024-01 … 2024-12' });
    expect(first.getAttribute('aria-pressed')).toBe('false');
    expect(screen.getByRole('button', { name: '2. Land.Intake2: 2025-01 … 2025-12' }).getAttribute('aria-pressed')).toBe('true');

    fireEvent.click(first);
    expect(onPick).toHaveBeenCalledWith(1);
  });

  it('ручки меж є лише в названих меж і лише в режимі правки', () => {
    const open: DatasetSpec = { ...spec(), sources: spec().sources.map((source, index) => (index === 1 ? { ...source, toYearMonth: null } : source)) };
    const view = render(
      <TestProviders>
        <SourceTimeline spec={open} issues={[]} readOnly={false} onBoundary={vi.fn()} />
      </TestProviders>,
    );
    expect(document.querySelectorAll('[data-timeline-handle]')).toHaveLength(3);

    view.rerender(
      <TestProviders>
        <SourceTimeline spec={open} issues={[]} readOnly onBoundary={vi.fn()} />
      </TestProviders>,
    );
    expect(document.querySelectorAll('[data-timeline-handle]')).toHaveLength(0);
  });
});
