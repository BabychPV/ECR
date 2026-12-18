import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { enterLane, laneOf, MaxWaitMs, QuietMs, setRequestLaneForTests } from '../requestLane';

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
});
