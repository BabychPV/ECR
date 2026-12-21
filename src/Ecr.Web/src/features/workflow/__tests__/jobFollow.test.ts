import { describe, it, expect } from 'vitest';
import { FannedOut, PollMs, SucceededWithErrors, outcomeOf, pollInterval } from '../jobFollow';

/**
 * Following a background task (directive №09 `W8` item 7).
 *
 * ⛔ This did not exist at all: "Recalculate" showed a single toast "queued as
 * `4f2c…`" and forgot about the task forever. The operator got a GUID and
 * did not learn either when the numbers were updated or that the task failed — even though
 * `GET /api/v1/jobs/{id}` existed, and export had already gone through this same defect
 * (`ExportButton.tsx:60-73`).
 */
describe('стеження за фоновою задачею', () => {
  it('незавершену задачу опитує далі', () => {
    expect(pollInterval('Queued')).toBe(PollMs);
    expect(pollInterval('Running')).toBe(PollMs);
  });

  it('на кінцевому стані опитування ЗУПИНЯЄТЬСЯ', () => {
    // ⚠ Otherwise a finished task would be polled forever — a request per second from
    // every open tab.
    expect(pollInterval('Succeeded')).toBe(false);
    expect(pollInterval('Failed')).toBe(false);
    expect(pollInterval(undefined)).toBe(false);
  });

  it('розрізняє успіх, збій і «ще виконується»', () => {
    expect(outcomeOf('Queued', false)).toBe('running');
    expect(outcomeOf('Running', false)).toBe('running');
    expect(outcomeOf(undefined, false)).toBe('running');
    expect(outcomeOf('Succeeded', false)).toBe('succeeded');
    expect(outcomeOf('Failed', false)).toBe('failed');
  });

  it('«стан прочитати не вдалося» — це не «ще виконується»', () => {
    // ⛔ `GET /jobs/{id}` requires a separate permission (`System.ViewHealth`,
    // `Q-156`). Without it the button would spin forever: the operator would see
    // "recalculating" on a task whose state is simply not shown to them.
    expect(outcomeOf(undefined, true)).toBe('unknown');
    expect(outcomeOf('Running', true)).toBe('unknown');
  });
});

/**
 * P4 FR-9.8: the schedule parent is `Succeeded` right after fan-out — the documents are not yet
 * calculated. "Completed" — only when M = N are done and errors K = 0.
 */
describe('стеження за розкладом перерахунку проєкту', () => {
  it('розкладено, дочірні ще рахуються — опитування триває, підсумок «виконується»', () => {
    // ⛔ The mutation "without `effectiveState`" gives `false` and `succeeded` here.
    expect(pollInterval('Succeeded', FannedOut)).toBe(PollMs);
    expect(outcomeOf('Succeeded', false, FannedOut)).toBe('running');
  });

  it('усі дочірні виконано — «виконано», опитування зупиняється', () => {
    expect(pollInterval('Succeeded', 'Succeeded')).toBe(false);
    expect(outcomeOf('Succeeded', false, 'Succeeded')).toBe('succeeded');
  });

  it('частина дочірніх з помилками — `partial`, не «виконано»', () => {
    expect(pollInterval('Succeeded', SucceededWithErrors)).toBe(false);
    expect(outcomeOf('Succeeded', false, SucceededWithErrors)).toBe('partial');
  });

  it('провалений батько не маскується похідним станом, нечитабельний — `unknown`', () => {
    expect(outcomeOf('Failed', false, 'Failed')).toBe('failed');
    expect(outcomeOf('Succeeded', true, FannedOut)).toBe('unknown');
  });

  it('задача без розкладу (`effectiveState` відсутній) — як раніше', () => {
    expect(outcomeOf('Succeeded', false, null)).toBe('succeeded');
    expect(pollInterval('Succeeded', null)).toBe(false);
  });
});
