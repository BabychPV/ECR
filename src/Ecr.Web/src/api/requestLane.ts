/**
 * ✎ perf-open (all1217): черговість запитів на відкритті документа — спершу те, без чого сітки немає, решта — слідом.
 *
 * Причина (замір на копії live, Land doc 96 і HSE401 doc 93): відкриття документа пускало ~15 GET одночасно — картка,
 * перелік таблиць, зріз, і поруч журнал, Issues за рік, перевірки, цілі подання, історія, обговорення, стан розрахунку…
 * Браузер тримає ≤ 6 з'єднань на хост (HTTP/1.1), а сервер ділить ЦП між усіма: зріз, що сам іде ~0,35 с, на відкритті
 * йшов 2,5–5 с, і перша комірка з'являлась через 5–10 с. Тут — одне правило для всіх екранів документа:
 * <list>
 * - **головні** (картка `GET …/documents/{id}`, перелік таблиць `…/tables`, зріз `…/tables/{id}/compact[?rows=N]`) йдуть одразу;
 * - **решта GET у межах документа** (`…/documents/{id}/…`) чекають, доки головних у польоті немає `QuietMs` поспіль
 *   (між карткою й зрізом React монтує сітку ~0,1–0,2 с), але не довше за `MaxWaitMs` — нічого не голодує.
 * </list>
 * Дані й порядок відповідей не змінюються — лише момент відправлення. Зміни (POST/PATCH/PUT/DELETE) і все поза
 * документом (сесія, довідники, переліки) не чекають ніколи.
 *
 * ⚠ У vitest вимкнено (`MODE === 'test'`): тести з підміненим `fetch` тримають зріз «у польоті» навмисно, і черга
 * додавала б їм секунди очікування. Поведінку черги стереже власний тест (`requestLane.test.ts`), відкриття — e2e.
 */

/** Скільки тиші (жодного головного запиту в польоті) вважати «головне прочитано». */
export const QuietMs = 300;

/** Найдовше очікування другорядного запиту, поки читається головне. */
export const MaxWaitMs = 2500;

/**
 * perf-doc-open-requests: how many of the requests that WAITED go at once. The browser keeps 6 connections per host; all of them released
 * together (17 on a year document) took every connection, and the grid's own code, the Lookup names and a save stood behind them.
 * One connection always stays free (with two, the last panel answer came 1 s later than before; with one, as before). Only the ones that waited are counted: whatever is asked for later (a click, a save) goes at once.
 */
export const MaxDeferredInFlight = 5;

/** A request that has not ended by then gives its place to the next one (longer than the slowest panel read measured, 3.5 s). */
export const SlotHoldMs = 5000;

const documentPath = /^\/api\/v1\/documents\/\d+(?:[/?]|$)/;
const criticalPath = /^\/api\/v1\/documents\/\d+(?:\/opening|\/tables(?:\/\d+\/compact)?)?(?:\?.*)?$/;

/** Шлях без походження (`http://host`), якщо його передали повним. */
function pathOf(input: string): string {
  if (input.startsWith('/')) return input;
  try {
    const url = new URL(input);
    return url.pathname + url.search;
  } catch {
    return input;
  }
}

/** Клас запиту для черги: головний, другорядний чи поза чергою. */
export function laneOf(input: string, method: string | undefined): 'critical' | 'deferred' | 'free' {
  if ((method ?? 'GET').toUpperCase() !== 'GET') return 'free';
  const path = pathOf(input);
  if (criticalPath.test(path)) return 'critical';
  return documentPath.test(path) ? 'deferred' : 'free';
}

let enabled = import.meta.env.MODE !== 'test';
let inFlight = 0;
let quietTimer: ReturnType<typeof setTimeout> | undefined;
let deferredInFlight = 0;

/** A waiting request; `overdue` — it waited `MaxWaitMs` and no longer waits for the main reads, only for a free place. */
interface Waiter {
  overdue: boolean;
  readonly release: () => void;
}
const waiters = new Set<Waiter>();

/** Lets waiting requests in, oldest first, while there are free places. */
function releaseNext(): void {
  for (const waiter of [...waiters]) {
    if (deferredInFlight >= MaxDeferredInFlight) return;
    if (waiter.overdue || !busy()) waiter.release();
  }
}

/** Takes a place; the result gives it back (once), and so does `SlotHoldMs`. */
function takeSlot(): () => void {
  deferredInFlight += 1;
  let held = true;
  const giveBack = (): void => {
    if (!held) return;
    held = false;
    clearTimeout(hold);
    deferredInFlight = Math.max(0, deferredInFlight - 1);
    releaseNext();
  };
  const hold = setTimeout(giveBack, SlotHoldMs);

  return giveBack;
}

function onCriticalEnd(): void {
  inFlight = Math.max(0, inFlight - 1);
  if (inFlight > 0) return;
  // Тиша рахується й без тих, хто чекає: другорядний, що прийде між карткою й зрізом, теж почекає.
  clearTimeout(quietTimer);
  quietTimer = setTimeout(() => {
    quietTimer = undefined;
    releaseNext();
  }, QuietMs);
}

/** Чи зараз «головне ще читається» (головний у польоті або щойно завершився). */
function busy(): boolean {
  return inFlight > 0 || quietTimer !== undefined;
}

/**
 * Пропускає запит у мережу за правилом черги. Повертає функцію, яку треба викликати, коли відповідь отримано (або
 * запит упав), — для головних вона знімає їх із польоту.
 * ⚠ Обіцянку — ЛИШЕ коли запит справді чекає: інакше функцію одразу, без зайвого такту мікрочерги (інакше змінився б
 * порядок подій у всіх запитах застосунку, і на ньому вже тримаються тести екранів).
 */
export function enterLane(input: string, method: string | undefined): (() => void) | Promise<() => void> {
  if (!enabled) return noop;
  const lane = laneOf(input, method);

  if (lane === 'critical') {
    inFlight += 1;
    clearTimeout(quietTimer);
    quietTimer = undefined;
    let done = false;
    return () => {
      if (done) return;
      done = true;
      onCriticalEnd();
    };
  }

  if (lane === 'deferred' && busy()) {
    return new Promise<() => void>((resolve) => {
      const waiter: Waiter = {
        overdue: false,
        release: () => {
          clearTimeout(cap);
          waiters.delete(waiter);
          resolve(takeSlot());
        },
      };
      const cap = setTimeout(() => {
        waiter.overdue = true;
        releaseNext();
      }, MaxWaitMs);
      waiters.add(waiter);
    });
  }

  return noop;
}

function noop(): void {}

/** Лише для тестів: увімкнути/вимкнути чергу й скинути її стан. */
export function setRequestLaneForTests(on: boolean): void {
  enabled = on;
  inFlight = 0;
  clearTimeout(quietTimer);
  quietTimer = undefined;
  for (const waiter of [...waiters]) waiter.release();
  deferredInFlight = 0;
}
