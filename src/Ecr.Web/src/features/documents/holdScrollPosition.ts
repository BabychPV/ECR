/**
 * ✎ Борги 27.11 (п. 8, флейк `periodNavBounds.spec.ts:89` «scrollY 120 -> 0»): після перемикання періоду сторінка тримає
 * збережену прокрутку, доки розкладка добирається, — за ЧАСОМ, а не за кількістю кадрів.
 *
 * ⛔ Що було: повтор `scrollTo` 40 кадрів (~0,7 с) від моменту, коли картка й перелік таблиць періоду вже є. Зрізи таблиць
 * (сітка) вантажаться ПІСЛЯ цього — і коли вони йшли довше за 40 кадрів (стенд під навантаженням), скелет сітки, нижчий за
 * вікно, притискав прокрутку до 0 уже після кінця повтору, і людина опинялась нагорі сторінки. Тепер повтор живе
 * {@link HoldScrollBudgetMs}: сторінка знову виросла — позиція повертається. Рух людини (колесо, дотик, клавіша, клік)
 * зупиняє утримання одразу — її рух важливіший.
 */
export const HoldScrollBudgetMs = 5_000;

const UserScroll = ['wheel', 'touchstart', 'keydown', 'mousedown'] as const;

export interface HoldScrollEnvironment {
  readonly scrollY: () => number;
  readonly scrollTo: (y: number) => void;
  /** Висота сторінки: зміна висоти - розкладка (скелет, зрізи), а не чийсь рух прокрутки. */
  readonly pageHeight: () => number;
  readonly requestFrame: (callback: () => void) => number;
  readonly cancelFrame: (handle: number) => void;
  readonly now: () => number;
  readonly addEventListener: (type: string, listener: () => void) => void;
  readonly removeEventListener: (type: string, listener: () => void) => void;
}

const browser: HoldScrollEnvironment = {
  scrollY: () => window.scrollY,
  scrollTo: (y) => window.scrollTo({ top: y }),
  pageHeight: () => document.documentElement.scrollHeight,
  requestFrame: (callback) => window.requestAnimationFrame(callback),
  cancelFrame: (handle) => window.cancelAnimationFrame(handle),
  now: () => performance.now(),
  addEventListener: (type, listener) => window.addEventListener(type, listener, { passive: true, once: true }),
  removeEventListener: (type, listener) => window.removeEventListener(type, listener),
};

/** Утримує прокрутку на `y`; повертає «зупинити» (розмонтування, новий перемикач). */
export function holdScrollPosition(
  y: number,
  budgetMs: number = HoldScrollBudgetMs,
  env: HoldScrollEnvironment = browser,
): () => void {
  const started = env.now();
  let frame = 0;
  let stopped = false;
  const stop = (): void => {
    if (stopped) return;
    stopped = true;
    env.cancelFrame(frame);
    for (const type of UserScroll) env.removeEventListener(type, stop);
  };
  for (const type of UserScroll) env.addEventListener(type, stop);

  // ✎ periodnav-scroll (30.11, e2e periodNavBounds:93; на main 14 із 20 повторів): утримання попереднього перемикання
  // (5 с) тягло прокрутку назад і тоді, коли її рушила не розкладка: scrollTo(120) (скролбар, скрипт) за незмінної висоти
  // сторінки відкочувався до збереженої позиції, а наступне перемикання запам'ятовувало вже 0. Позиція змінилась, а висота
  // ні - це чужий рух: утримання знімається, як і від колеса/клавіші.
  let seenY = env.scrollY();
  let seenHeight = env.pageHeight();
  const retry = (): void => {
    if (stopped) return;
    const height = env.pageHeight();
    if (env.scrollY() !== seenY && height === seenHeight) {
      stop();
      return;
    }
    if (Math.abs(env.scrollY() - y) > 1) env.scrollTo(y);
    seenY = env.scrollY();
    seenHeight = height;
    if (env.now() - started < budgetMs) frame = env.requestFrame(retry);
    else stop();
  };
  env.scrollTo(y);
  seenY = env.scrollY();
  frame = env.requestFrame(retry);

  return stop;
}
