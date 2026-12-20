/**
 * The heading class to which the APPLICATION ITSELF moves focus.
 *
 * ⛔ A constant, not a string at the call site, and this is not pedantry: the class lives in
 * `motion.css`, and is used in three different places (`PageHeader`,
 * `NotFoundPage`, `AccessDeniedPage`). A scattered literal diverges silently —
 * it was renamed in the CSS, two of the three files kept the old one, and the ring in them
 * became loud again without anything breaking.
 *
 * ⚠ What exactly it means: focus was moved here by CODE (on route mount), not by
 * the user. Do not put it on targets where the user arrives deliberately — like
 * `<main>` via the "Skip navigation" link: a regular visible
 * ring is needed there. The analysis is in the comment above the rule in `motion.css`.
 */
export const RouteHeadingClass = 'ecr-route-heading';
