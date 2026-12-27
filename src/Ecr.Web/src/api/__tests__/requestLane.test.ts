import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { enterLane, laneOf, MaxDeferredInFlight, MaxWaitMs, QuietMs, setRequestLaneForTests, SlotHoldMs } from '../requestLane';

/**
 * ✎ perf-open (all1217): черговість запитів відкриття документа. Мутації: другорядний не чекає головного → червоне
 * «чекає»; чекає без межі → червоне «межа»; зміна (PATCH) чи запит поза документом чекає → червоне «класи».
 */
describe('requestLane', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    setRequestLaneForTests(true);
  });

  afterEach(() => {
    setRequestLaneForTests(false);
    vi.useRealTimers();
  });

  it('класи: картка, перелік таблиць і зріз — головні; решта GET документа — другорядні; зміни й поза документом — вільні', () => {
    expect(laneOf('/api/v1/documents/96?periodKey=202601', 'GET')).toBe('critical');
    expect(laneOf('/api/v1/documents/96', undefined)).toBe('critical');
    expect(laneOf('/api/v1/documents/96/opening', 'GET')).toBe('critical');
    expect(laneOf('/api/v1/documents/96/tables?periodKey=202601', 'GET')).toBe('critical');
    expect(laneOf('/api/v1/documents/96/tables/56613/compact', 'GET')).toBe('critical');
    expect(laneOf('/api/v1/documents/93/tables/55273/compact?rows=100', 'GET')).toBe('critical');
    expect(laneOf('http://localhost:5391/api/v1/documents/93/tables/55273/compact', 'GET')).toBe('critical');

    expect(laneOf('/api/v1/documents/96/calculation-issues?periodKey=202601&year=true', 'GET')).toBe('deferred');
    expect(laneOf('/api/v1/documents/96/tables/status?periodKey=202601', 'GET')).toBe('deferred');
    expect(laneOf('/api/v1/documents/96/tables/56613/required-inputs', 'GET')).toBe('deferred');
    expect(laneOf('/api/v1/documents/96/required-inputs?periodKey=202601', 'GET')).toBe('deferred');
    expect(laneOf('/api/v1/documents/96/header', 'GET')).toBe('deferred');

    expect(laneOf('/api/v1/documents/96/cells', 'PATCH')).toBe('free');
    expect(laneOf('/api/v1/documents/96/recalculate', 'POST')).toBe('free');
    expect(laneOf('/api/v1/documents/summary?periodKey=202601', 'GET')).toBe('free');
    expect(laneOf('/api/v1/documents?pageSize=50', 'GET')).toBe('free');
    expect(laneOf('/api/v1/registries/LAND_AREA/entries', 'GET')).toBe('free');
    expect(laneOf('/api/v1/me', 'GET')).toBe('free');
  });

  it('другорядний чекає, доки головні не завершаться і не мине тиша', async () => {
    const leaveCard = await enterLane('/api/v1/documents/96', 'GET');
    let sent = false;
    const deferred = Promise.resolve(enterLane('/api/v1/documents/96/header', 'GET')).then(() => {
      sent = true;
    });

    await vi.advanceTimersByTimeAsync(100);
    expect(sent).toBe(false);

    leaveCard();
    // між карткою й зрізом — зріз стартує до кінця тиші: другорядний чекає далі
    await vi.advanceTimersByTimeAsync(QuietMs - 50);
    const leaveSlice = await enterLane('/api/v1/documents/96/tables/1/compact', 'GET');
    await vi.advanceTimersByTimeAsync(QuietMs);
    expect(sent).toBe(false);

    leaveSlice();
    await vi.advanceTimersByTimeAsync(QuietMs + 1);
    await deferred;
    expect(sent).toBe(true);
  });

  it('межа очікування: головний висить — другорядний іде через MaxWaitMs', async () => {
    await enterLane('/api/v1/documents/93/tables/1/compact', 'GET');
    let sent = false;
    void Promise.resolve(enterLane('/api/v1/documents/93/calc-status?periodKey=202601', 'GET')).then(() => {
      sent = true;
    });

    await vi.advanceTimersByTimeAsync(MaxWaitMs - 10);
    expect(sent).toBe(false);
    await vi.advanceTimersByTimeAsync(20);
    expect(sent).toBe(true);
  });

  it('вільні й другорядні без головних — одразу', async () => {
    await enterLane('/api/v1/documents/96/tables/1/compact', 'GET');
    // Зміна не чекає навіть такту мікрочерги: функція виходу — одразу, не обіцянка.
    expect(typeof enterLane('/api/v1/documents/96/cells', 'PATCH')).toBe('function');

    setRequestLaneForTests(true);
    expect(typeof enterLane('/api/v1/documents/96/header', 'GET')).toBe('function');
  });

  /** `count` panel requests that waited for the slice; `sent` — those already let into the network, with the way to end each. */
  async function openWithPanels(count: number): Promise<Map<number, () => void>> {
    const sent = new Map<number, () => void>();
    const leaveSlice = await enterLane('/api/v1/documents/7/tables/1/compact', 'GET');
    for (let index = 0; index < count; index += 1) {
      void Promise.resolve(enterLane(`/api/v1/documents/7/panel-${String(index)}`, 'GET')).then((leave) => sent.set(index, leave));
    }
    leaveSlice();
    await vi.advanceTimersByTimeAsync(QuietMs + 1);

    return sent;
  }

  it('after the slice the waiting panel requests go a few at a time, the next one when one ends (also when it failed)', async () => {
    const sent = await openWithPanels(12);
    expect([...sent.keys()]).toEqual(Array.from({ length: MaxDeferredInFlight }, (_, index) => index));

    sent.get(1)?.();
    sent.get(1)?.(); // the end counted twice would let an extra request in
    await vi.advanceTimersByTimeAsync(0);
    expect(sent.size).toBe(MaxDeferredInFlight + 1);
  });

  it('while panel requests wait, a save, another table and anything newly opened go at once', async () => {
    const sent = await openWithPanels(12);
    expect(sent.size).toBe(MaxDeferredInFlight);

    expect(typeof enterLane('/api/v1/documents/7/workflow/history?periodKey=209901', 'GET')).toBe('function');
    expect(typeof enterLane('/api/v1/documents/7/cells', 'PATCH')).toBe('function');
    expect(typeof enterLane('/api/v1/documents/7/tables/2/compact', 'GET')).toBe('function');

    // The new slice is read first: a panel request that ends does not let the next one in.
    sent.get(0)?.();
    await vi.advanceTimersByTimeAsync(0);
    expect(sent.size).toBe(MaxDeferredInFlight);
  });

  it('panel requests that never end hold the others only for a limited time', async () => {
    const sent = await openWithPanels(12);
    await vi.advanceTimersByTimeAsync(SlotHoldMs - QuietMs);
    expect(sent.size).toBe(MaxDeferredInFlight);

    await vi.advanceTimersByTimeAsync(2 * SlotHoldMs);
    expect(sent.size).toBe(12);
  });
});
