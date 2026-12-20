import { describe, expect, it } from 'vitest';
import { specFromTable, addSource, setBoundary, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';
import { timelineLayout } from '../timelineLayout';

/** Timeline layout: shared axis, closed and open bounds, year ticks. */
const schema: DatasetSourceSchema = {
  viewName: 'v',
  exists: true,
  columns: [{ name: 'Volume', kind: 'Number', typeName: 'decimal', isService: false, isCompanion: false }],
};

function two(): DatasetSpec {
  const first = specFromTable('W', { en: 'W' }, null, { templateCode: 'Land', sheetCode: 'S', tableCode: 'Old', shape: 'Wide' }, schema);
  return addSource(first, { ...first.sources[0]!, tableCode: 'New' });
}

describe('timelineLayout', () => {
  it('без жодної межі малювати нічого', () => {
    expect(timelineLayout(two())).toBeNull();
  });

  it('закриті межі ділять вісь пропорційно місяцям', () => {
    let spec = setBoundary(two(), 1, 'from', 202601);
    spec = setBoundary(spec, 1, 'to', 202606);
    spec = setBoundary(spec, 2, 'from', 202607);
    spec = setBoundary(spec, 2, 'to', 202612);

    const layout = timelineLayout(spec);
    expect(layout?.bars).toEqual([
      { ordinal: 1, left: 0, width: 0.5, openStart: false, openEnd: false },
      { ordinal: 2, left: 0.5, width: 0.5, openStart: false, openEnd: false },
    ]);
    expect(layout?.ticks).toEqual([{ year: 2026, left: 0 }]);
  });

  it('відкритий бік тягнеться до краю осі із запасом', () => {
    let spec = setBoundary(two(), 1, 'to', 202606);
    spec = setBoundary(spec, 2, 'from', 202607);

    const bars = timelineLayout(spec)?.bars ?? [];
    expect(bars[0]).toMatchObject({ left: 0, openStart: true, openEnd: false });
    expect(bars[1]).toMatchObject({ openStart: false, openEnd: true });
    // The bars adjoin without a gap and together occupy the whole axis.
    expect((bars[0]?.left ?? 0) + (bars[0]?.width ?? 0)).toBeCloseTo(bars[1]?.left ?? -1, 10);
    expect((bars[1]?.left ?? 0) + (bars[1]?.width ?? 0)).toBeCloseTo(1, 10);
  });

  it('межі навиворіт дають порожню смугу, а не відʼємну ширину', () => {
    let spec = setBoundary(two(), 1, 'from', 202612);
    spec = setBoundary(spec, 1, 'to', 202601);
    expect(timelineLayout(spec)?.bars[0]?.width).toBe(0);
  });
});
