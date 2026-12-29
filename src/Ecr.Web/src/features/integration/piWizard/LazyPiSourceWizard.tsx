import { Suspense, type ComponentProps, type JSX } from 'react';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⚠ The wizard is a separate chunk: the Sources route is close to the `D-132` budget (≈237 KB against a limit of 250), and the wizard is needed
 * only after a click on "Add PI data".
 */
const Wizard = lazyPart(async () => ({ default: (await import('./PiSourceWizard')).PiSourceWizard }), DialogNotLoaded);

export function LazyPiSourceWizard(props: ComponentProps<typeof Wizard>): JSX.Element {
  return (
    <Suspense fallback={null}>
      <Wizard {...props} />
    </Suspense>
  );
}

/** Transports for which the wizard opens (the RTQP/AF catalog). */
export function supportsPiWizard(transport: string): boolean {
  return transport === 'PiSqlClient';
}
