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

/** Найдовше очікування другорядного запиту. */
export const MaxWaitMs = 2500;

const documentPath = /^\/api\/v1\/documents\/\d+(?:[/?]|$)/;
const criticalPath = /^\/api\/v1\/documents\/\d+(?:\/tables(?:\/\d+\/compact)?)?(?:\?.*)?$/;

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
const waiters = new Set<() => void>();

function releaseAll(): void {
  for (const release of [...waiters]) release();
}

function onCriticalEnd(): void {
  inFlight = Math.max(0, inFlight - 1);
  if (inFlight > 0) return;
  // Тиша рахується й без тих, хто чекає: другорядний, що прийде між карткою й зрізом, теж почекає.
  clearTimeout(quietTimer);
  quietTimer = setTimeout(() => {
    quietTimer = undefined;
    if (inFlight === 0) releaseAll();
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
      const release = (): void => {
        clearTimeout(cap);
        waiters.delete(release);
        resolve(noop);
      };
      const cap = setTimeout(release, MaxWaitMs);
      waiters.add(release);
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
  releaseAll();
}
