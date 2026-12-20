import { cssVariablesResolver } from './cssVariables';
import { theme } from './theme';

/**
 * Settings of `MantineProvider` shared by the app and by test fixtures.
 *
 * ⛔ **Why this is a separate export and not two identical calls.** Before `UI-01` there
 * were two: `App.tsx` and `src/test/__tests__/a11yFixtures.tsx` each built
 * its own `<MantineProvider theme={theme}>`. When `UI-01` added
 * `cssVariablesResolver`, it reached only `App.tsx` — and the `a11y` gate,
 * two of the seven, started running the app on Mantine's default variables, i.e.
 * checking what is not on screen.
 *
 * ⚠ The duplicate did not "diverge through carelessness": it will diverge again at the
 * next provider prop, no matter how many times it is reminded about.
 * So the divergence was removed **by construction** — both places spread one
 * object, and a new prop physically lands in both.
 *
 * ⚠ The colour scheme is NOT included here: the app takes the system one
 * (`defaultColorScheme="auto"`), while the a11y suite forces each one
 * (`forceColorScheme`) — these are different intents, and merging them into one would be worse than
 * the duplicate.
 *
 * ⚠ The type is NOT narrowed to `Pick<MantineProviderProps, …>`: the project has
 * `exactOptionalPropertyTypes` on, and `Pick` would give `theme?: … | undefined`, so
 * passing this `theme` back into `MantineProvider` would become a type error. Let
 * the type be inferred — it is more precise than `Pick` anyway.
 */
export const mantineProviderProps = {
  theme,
  cssVariablesResolver,
} as const;
