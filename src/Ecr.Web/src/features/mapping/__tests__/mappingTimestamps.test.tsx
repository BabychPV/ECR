import { describe, it, expect } from 'vitest';
import { render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MappingGaps } from '@/features/mapping/MappingGaps';
import { MappingRows } from '@/features/mapping/MappingRows';
import { formatDateTime } from '@/shared/format';
import { testTheme } from '@/test/render';

/**
 * `UI-07`: telemetry labels in the mapping view — with SECONDS.
 *
 * ⛔ This is not "one more page for the set". The default of `Timestamp` is `timeStyle:
 * 'short'`, i.e. without seconds, and for "when the task started" this is enough. Not
 * here: the label of a source point differs from the neighbouring one precisely by a second, and without
 * them two different measurements within one minute look the SAME — i.e. the mapping
 * view stops showing what it is opened for (a gap in the
 * series, `ІНТ-3.3`).
 *
 * ⚠ The expected text is taken from `formatDateTime` of the same module with the same
 * options, and is not written as a literal: a literal would be a check of the ICU version in
 * Node. So that the equality does not become empty, it is separately proven that the seconds are
 * REALLY visible and that the result differs from the default form without them.
 */

const Precise = { dateStyle: 'medium', timeStyle: 'medium' } as const;

/** A label with NON-ZERO seconds — otherwise the proof is empty. */
const Moment = '2026-09-19T18:51:58Z';

function show(node: React.ReactElement): void {
  render(<MantineProvider theme={testTheme}>{node}</MantineProvider>);
}

function timeNode(): HTMLElement | null {
  return document.querySelector(`time[datetime="${Moment}"]`);
}

/** A minimal view: only what these two components read. */
const preview = {
  sourceEntityId: 1,
  code: 'SRC',
  displayName: null,
  fromUtc: '2026-09-19T00:00:00Z',
  toUtc: '2026-09-20T00:00:00Z',
  pointsSeen: 1,
  isTruncated: false,
  fields: [],
  rows: [
    {
      timestamp: Moment,
      sourcePath: 'AF\\Site\\Tag',
      valueNumeric: 12.4,
      valueString: null,
      quality: 'Good',
      targetRowKey: 'R1',
      targetColumnCode: 'C1',
      outcome: 'Mapped',
    },
  ],
  unmappedSourceFields: [{ sourcePath: 'AF\\Site\\Orphan', pointCount: 3, lastSeenUtc: Moment }],
  uncoveredColumns: [],
};

describe('Перегляд мапінгу: мітки телеметрії', () => {
  it('остання мітка незамапленого поля показує секунди', () => {
    show(<MappingGaps preview={preview as never} />);

    const node = timeNode();

    expect(node, 'мітку не намальовано елементом <time>').not.toBeNull();
    expect(node?.textContent).toBe(formatDateTime(Moment, Precise));

    /*
     * ⛔ Both halves below are mandatory. The first proves that seconds are
     * on screen; the second — that this is NOT the default form (otherwise the equality above
     * would stay green even without `precise`, if the default were ever changed).
     */
    expect(node?.textContent).toMatch(/\d{1,2}:\d{2}:\d{2}/);
    expect(node?.textContent).not.toBe(formatDateTime(Moment));
  });

  it('мітка точки в переліку рядків показує секунди', () => {
    show(<MappingRows preview={preview as never} />);

    const node = timeNode();

    expect(node, 'мітку не намальовано елементом <time>').not.toBeNull();
    expect(node?.textContent).toBe(formatDateTime(Moment, Precise));
    expect(node?.textContent).toMatch(/\d{1,2}:\d{2}:\d{2}/);
  });

  it('точне значення лишається в розмітці', () => {
    show(<MappingRows preview={preview as never} />);

    expect(timeNode()?.getAttribute('datetime')).toBe(Moment);
    expect(timeNode()?.getAttribute('title')).toBe(Moment);
  });
});
