import { describe, it, expect } from 'vitest';
import type { MappedFieldPreview, MappingPreview } from '@/api/types';
import { brokenMaps, hasNoGaps, windowFrom } from '@/features/mapping/api';
import { gapsView, mappingCounts } from '@/features/mapping/paused';

/**
 * Gap detection on the mapping side (`FR-13.14`).
 *
 * ⛔ A pure function is tested, not a screen: it decides what ends up
 * in the gap list. If this decision lived in JSX, it would be checked only by
 * review - i.e. not checked.
 */
function field(overrides: Partial<MappedFieldPreview>): MappedFieldPreview {
  return {
    fieldMapId: 1,
    sourceField: 'Flare_01_CO',
    outcome: 'Materialized',
    targetRowKey: 'Flare_01',
    targetColumnDefId: 100,
    targetColumnCode: 'CO_MASS',
    aggregation: 'Sum',
    sourceUnitCode: 'kg',
    targetUnitCode: 't',
    pointCount: 3,
    foldedValue: '42',
    isActive: true,
    pendingSourceUnitChange: null,
    ...overrides,
  };
}

function preview(overrides: Partial<MappingPreview>): MappingPreview {
  return {
    sourceEntityId: 1,
    code: 'FLARE_01',
    displayName: null,
    fromUtc: '2026-09-01T00:00:00Z',
    toUtc: '2026-09-08T00:00:00Z',
    pointsSeen: 3,
    isTruncated: false,
    fields: [],
    rows: [],
    unmappedSourceFields: [],
    uncoveredColumns: [],
    ...overrides,
  };
}

describe('Розриви мапінгу', () => {
  it('мапінг без жодного рядка джерела — розрив (`NoData`)', () => {
    // ⛔ This is a typo in the AF path. The collection is "successful", zero points, and in
    // the run log it looks healthy.
    const broken = brokenMaps([
      field({ fieldMapId: 1 }),
      field({ fieldMapId: 2, outcome: 'NoData', pointCount: 0, foldedValue: null }),
    ]);

    expect(broken.map((f) => f.fieldMapId)).toEqual([2]);
  });

  it('мапінг на зниклу колонку — розрив (`TargetMissing`)', () => {
    const broken = brokenMaps([field({ outcome: 'TargetMissing', targetColumnCode: null })]);

    expect(broken).toHaveLength(1);
  });

  it('`RawOnly` розривом НЕ є: точки лишаються сирими навмисно (`D-118`)', () => {
    // ⚠ The most important of the four tests. Calling a legitimate state a defect is
    // the fastest way to make people stop reading the gap list.
    expect(brokenMaps([field({ outcome: 'RawOnly', targetRowKey: null })])).toHaveLength(0);
  });

  it('«розривів немає» враховує всі три переліки, а не один', () => {
    expect(hasNoGaps(preview({ fields: [field({})] }))).toBe(true);

    expect(
      hasNoGaps(
        preview({
          unmappedSourceFields: [
            { sourcePath: 'Flare_01_NOx', pointCount: 2, lastSeenUtc: '2026-09-02T00:00:00Z' },
          ],
        }),
      ),
    ).toBe(false);

    expect(
      hasNoGaps(
        preview({
          uncoveredColumns: [
            {
              tableDefId: 50,
              columnDefId: 101,
              code: 'CH4_MASS',
              header: 'CH4',
              isRequired: true,
              isUnfillable: true,
            },
          ],
        }),
      ),
    ).toBe(false);
  });
});

describe('Призупинений мапінг (`BE-27`)', () => {
  it('лічильник діючих не бере призупинені', () => {
    const counts = mappingCounts([
      field({ fieldMapId: 1 }),
      field({ fieldMapId: 2, isActive: false }),
      field({ fieldMapId: 3, isActive: false }),
    ]);

    expect(counts).toEqual({ active: 1, paused: 2 });
  });

  it('усі діючі — призупинених нуль', () => {
    expect(mappingCounts([field({ fieldMapId: 1 }), field({ fieldMapId: 2 })])).toEqual({
      active: 2,
      paused: 0,
    });
  });

  it('призупинений `NoData` розривом не є: пауза — рішення людини', () => {
    // ⚠ The same principle as `RawOnly`: a deliberate choice is not counted as a defect.
    const view = gapsView(
      preview({
        fields: [
          field({ fieldMapId: 1 }),
          field({ fieldMapId: 2, outcome: 'NoData', pointCount: 0, isActive: false }),
        ],
      }),
    );

    expect(brokenMaps(view.fields)).toHaveLength(0);
    expect(hasNoGaps(view)).toBe(true);
  });

  it('діючий `NoData` поруч із призупиненим лишається розривом', () => {
    const view = gapsView(
      preview({
        fields: [
          field({ fieldMapId: 1, outcome: 'NoData', isActive: true }),
          field({ fieldMapId: 2, outcome: 'NoData', isActive: false }),
        ],
      }),
    );

    expect(brokenMaps(view.fields).map((f) => f.fieldMapId)).toEqual([1]);
  });

  it('поле лише з призупиненим мапінгом лишається «йде нікуди»', () => {
    // ⛔ The server counts `unmappedSourceFields` by the active ones; the presence of a record in
    // `fields` does not make a field covered.
    const unmapped = [
      { sourcePath: 'Flare_01_NOx', pointCount: 7, lastSeenUtc: '2026-09-02T00:00:00Z' },
    ];
    const view = gapsView(
      preview({
        fields: [field({ fieldMapId: 5, sourceField: 'Flare_01_NOx', isActive: false })],
        unmappedSourceFields: unmapped,
      }),
    );

    expect(view.unmappedSourceFields).toEqual(unmapped);
    expect(hasNoGaps(view)).toBe(false);
  });
});

describe('Вікно перегляду', () => {
  it('рахується назад від заданого моменту і не залежить від годинника', () => {
    // ⚠ A window taken from `new Date()` inside would make the test
    // non-reproducible, and the page one that re-queries the server on every
    // render.
    const window = windowFrom(new Date('2026-09-08T00:00:00Z'));

    expect(window.toUtc).toBe('2026-09-08T00:00:00.000Z');
    expect(window.fromUtc).toBe('2026-09-01T00:00:00.000Z');
  });
});
