import { lazy, Suspense, type ComponentProps, type JSX } from 'react';

/*
 * ⚠ Майстер — окремим чанком: маршрут Sources близько до бюджету `D-132` (≈237 КБ при межі 250), а майстер потрібен
 * лише після кліку «Add PI data».
 */
const Wizard = lazy(async () => ({ default: (await import('./PiSourceWizard')).PiSourceWizard }));

export function LazyPiSourceWizard(props: ComponentProps<typeof Wizard>): JSX.Element {
  return (
    <Suspense fallback={null}>
      <Wizard {...props} />
    </Suspense>
  );
}

/** Транспорти, для яких відкривається майстер (каталог RTQP/AF). */
export function supportsPiWizard(transport: string): boolean {
  return transport === 'PiSqlClient';
}
