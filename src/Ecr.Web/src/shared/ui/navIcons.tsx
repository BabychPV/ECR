import type { JSX, ReactNode } from 'react';

/**
 * Navbar item icons (card «navigation icons», continuation
 * `routes.ts`/`PR nav-arch #1`, `Q-276`).
 *
 * ⚠ `RouteHandle.icon` (`routes.ts`) is a string KEY (not a component): the route
 * registry was deliberately kept independent of the icon render form (`Q-276`:
 * «the field stays typed so that the PR that adds icons does not touch the form of
 * the entry - only the render library itself»). This card adds exactly the render
 * library - `navIcons` (key → component) and `NavIcon` (key → element) - without
 * touching the `RouteHandle` form.
 *
 * ⛔ No new dependency (`@tabler/icons-react`, `lucide-react`, etc.):
 * `package.json`/`package-lock.json` are tenant-exclusive files of this card,
 * and a new npm dependency for 16 small icons would cost disproportionately
 * much compared to hand-written inline SVG. Each icon below is 2-4 simple
 * `<path>`s, the same visual weight (line style, one stroke
 * width, rounded caps/joins, viewBox 24×24), so that the set reads as
 * ONE system, not as icons collected from different sources.
 *
 * ⚠ `stroke="currentColor"` (not its own color) - the icon inherits the color of
 * the navbar item text (`NavLink` itself controls the active/inactive color
 * via Mantine tokens), so light/dark theme parity requires
 * no separate work from this card: the icon color is always the same as the color of
 * the label next to it.
 *
 * ⛔ Every icon is `aria-hidden="true"`: it stands NEXT TO a text
 * label (`NavLink label`), which already is the item's accessible name. Without
 * `aria-hidden` a screen reader would announce the empty/duplicating `<svg>` content before
 * every navbar label.
 */

const StrokeWidth = 1.75;

/** A shared wrapper for size/accessibility attributes for each icon below. */
function Icon({ children }: { children: ReactNode }): JSX.Element {
  return (
    <svg
      width={20}
      height={20}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={StrokeWidth}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      {children}
    </svg>
  );
}

/** Documents - a sheet with a folded corner and text rows. */
function DocumentsIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M6 3h7l5 5v13a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1Z" />
      <path d="M13 3v5h5" />
      <path d="M8 12.5h8M8 16h5" />
    </Icon>
  );
}

/** Templates - a layout/grid (a sheet divided into sections). */
function TemplatesIcon(): JSX.Element {
  return (
    <Icon>
      <rect x="3.5" y="3.5" width="17" height="17" rx="1.5" />
      <path d="M3.5 9.5h17" />
      <path d="M9.5 9.5v11" />
    </Icon>
  );
}

/** Registries - a database (a stack of cylinders). */
function RegistriesIcon(): JSX.Element {
  return (
    <Icon>
      <ellipse cx="12" cy="5.5" rx="7" ry="2.75" />
      <path d="M5 5.5v6c0 1.52 3.13 2.75 7 2.75s7-1.23 7-2.75v-6" />
      <path d="M5 11.5v6c0 1.52 3.13 2.75 7 2.75s7-1.23 7-2.75v-6" />
    </Icon>
  );
}

/** Permits - a permit document with a stamp (a sheet and a «valid» mark). */
function PermitsIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M6 3h8l4 4v6.5" />
      <path d="M6 3a1 1 0 0 0-1 1v16a1 1 0 0 0 1 1h6" />
      <path d="M14 3v4h4" />
      <path d="M8 11.5h6M8 15h3" />
      <circle cx="17" cy="17.5" r="2.5" />
      <path d="M15.8 19.8 15.2 22l1.8-1 1.8 1-.6-2.2" />
    </Icon>
  );
}

/** Methodologies - a formula (sigma). */
function MethodologiesIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M17 5H7l5 7-5 7h10" />
    </Icon>
  );
}

/** Units - a measuring ruler with divisions. */
function UnitsIcon(): JSX.Element {
  return (
    <Icon>
      <rect x="3" y="8" width="18" height="8" rx="1" />
      <path d="M7 8v3M11 8v3M15 8v3M19 8v3" />
    </Icon>
  );
}

/** Gas composition - a flask with a liquid level and a bubble (gas composition, D-NEW). */
function GasCompositionIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M9.5 3h5M10.5 3v5.5L5.2 18.2A1.9 1.9 0 0 0 6.9 21h10.2a1.9 1.9 0 0 0 1.7-2.8L13.5 8.5V3" />
      <path d="M7.6 14h8.8" />
      <circle cx="11" cy="17.5" r="0.9" />
    </Icon>
  );
}

/** Flaring - a flare flame above a stack. */
function FlaringIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M12 3c1.8 2.2 3 3.8 3 5.6A3 3 0 0 1 9 8.6C9 6.8 10.2 5.2 12 3Z" />
      <path d="M12 12v9M9 21h6" />
    </Icon>
  );
}

/** Security - a shield with a mark. */
function SecurityIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M12 3.5 19 6v6c0 5-3.2 7.7-7 8.5-3.8-.8-7-3.5-7-8.5V6l7-2.5Z" />
      <path d="M9 12l2 2 4-4.5" />
    </Icon>
  );
}

/** Periods - a calendar. */
function PeriodsIcon(): JSX.Element {
  return (
    <Icon>
      <rect x="3.5" y="5" width="17" height="15.5" rx="2" />
      <path d="M3.5 10h17" />
      <path d="M8 3v4M16 3v4" />
    </Icon>
  );
}

/** Sources - a power/connection plug. */
function SourcesIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M7 6.5h10v4a5 5 0 0 1-10 0v-4Z" />
      <path d="M9.5 3v3.5M14.5 3v3.5" />
      <path d="M12 15.5V21" />
    </Icon>
  );
}

/** Mapping preview - mapping (opposite arrows). */
function MappingIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M6 8.5h13M15.5 5l3.5 3.5-3.5 3.5" />
      <path d="M18 15.5H5M8.5 12l-3.5 3.5 3.5 3.5" />
    </Icon>
  );
}

/** ✎ fx-admin-polish-2 AC-4 (C-12): report sets - a table view (a grid with a header), not the «mapping» arrows like Mapping preview. */
function ReportDatasetsIcon(): JSX.Element {
  return (
    <Icon>
      <rect x="4" y="5" width="16" height="14" rx="2" />
      <path d="M4 10h16M10 10v9" />
    </Icon>
  );
}

/** Data from PI - a series line above a time axis (`D-463`). */
function PiDataIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M4 19h16" />
      <path d="M4 15l4-5 4 3 4-7 4 4" />
    </Icon>
  );
}

/** Pipeline - three nodes connected in a chain (data pipeline steps). */
function PipelineIcon(): JSX.Element {
  return (
    <Icon>
      <circle cx="5" cy="12" r="2" />
      <circle cx="12" cy="12" r="2" />
      <circle cx="19" cy="12" r="2" />
      <path d="M7 12h3M14 12h3" />
    </Icon>
  );
}

/** Jobs - a gear (background processes). */
function JobsIcon(): JSX.Element {
  return (
    <Icon>
      <circle cx="12" cy="12" r="3" />
      <path d="M12 2.5v3M12 18.5v3M4.4 4.4l2.1 2.1M17.5 17.5l2.1 2.1M2.5 12h3M18.5 12h3M4.4 19.6l2.1-2.1M17.5 6.5l2.1-2.1" />
    </Icon>
  );
}

/** Audit trail - a clock with a return arrow (history). */
function AuditIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M4.5 9A8 8 0 1 1 6 15.5" />
      <path d="M4.5 4.5V9h4.5" />
      <path d="M12 8v4.3l3 1.8" />
    </Icon>
  );
}

/** Consistency issues - a warning triangle with an exclamation mark. */
function ConsistencyIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M12 4 21 19.5H3L12 4Z" />
      <path d="M12 10v4" />
      <path d="M12 17h.01" />
    </Icon>
  );
}

/** Dependency graph - three nodes connected by arrows (source → consumers). */
function DependencyGraphIcon(): JSX.Element {
  return (
    <Icon>
      <circle cx="6" cy="6" r="2.5" />
      <circle cx="18" cy="12" r="2.5" />
      <circle cx="6" cy="18" r="2.5" />
      <path d="M8.2 7.3 15.8 10.7M8.2 16.7l7.6-3.4" />
    </Icon>
  );
}

/** Interface texts - a speech bubble with text rows (the string catalog). */
function UiStringsIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M4 5h16v10H11l-3.5 3.5V15H4V5Z" />
      <path d="M7 8.5h10M7 11.5h6" />
    </Icon>
  );
}

/** Health - a pulse (cardiogram). */
function HealthIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M3 12.5h4l2-5.5 4 11 2-5.5h6" />
    </Icon>
  );
}

/** My groups - people (two). */
function MyGroupsIcon(): JSX.Element {
  return (
    <Icon>
      <circle cx="9" cy="8" r="3" />
      <path d="M3.5 20c0-3.3 2.5-6 5.5-6s5.5 2.7 5.5 6" />
      <circle cx="17.5" cy="9.5" r="2.25" />
      <path d="M15.8 14.3c2.4.5 4.2 2.7 4.2 5.7" />
    </Icon>
  );
}

/** Notifications — bell. */
function NotificationsIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M6 9a6 6 0 1 1 12 0c0 4 1.5 5.5 1.5 5.5h-15S6 13 6 9Z" />
      <path d="M10 18.5a2 2 0 0 0 4 0" />
    </Icon>
  );
}

/** Campaign — a flag on a pole: the campaign has a finish, and someone has not reached it yet. */
function CampaignIcon(): JSX.Element {
  return (
    <Icon>
      <path d="M5 21V4" />
      <path d="M5 4h11l-2 4 2 4H5" />
    </Icon>
  );
}

/**
 * Key → component. Keys match the string values of `handle.icon` in
 * `routes.ts` — one nav item, one key, one icon.
 */
const navIcons: Record<string, () => JSX.Element> = {
  documents: DocumentsIcon,
  templates: TemplatesIcon,
  registries: RegistriesIcon,
  permits: PermitsIcon,
  methodologies: MethodologiesIcon,
  units: UnitsIcon,
  gasComposition: GasCompositionIcon,
  flaring: FlaringIcon,
  security: SecurityIcon,
  periods: PeriodsIcon,
  sources: SourcesIcon,
  mapping: MappingIcon,
  reportDatasets: ReportDatasetsIcon,
  pipeline: PipelineIcon,
  piData: PiDataIcon,
  jobs: JobsIcon,
  audit: AuditIcon,
  consistency: ConsistencyIcon,
  dependencyGraph: DependencyGraphIcon,
  uiStrings: UiStringsIcon,
  health: HealthIcon,
  notifications: NotificationsIcon,
  campaign: CampaignIcon,
  myGroups: MyGroupsIcon,
};

/**
 * Renders a navbar item icon by the `handle.icon` key.
 *
 * ⚠ No key or key not found in `navIcons` — returns `null` rather than
 * throwing: a missing/wrong icon must not break the navbar render (the label
 * remains the item's accessible name anyway).
 */
export function NavIcon({ name }: { name?: string | undefined }): JSX.Element | null {
  if (name === undefined) return null;

  const Component = navIcons[name];
  return Component ? <Component /> : null;
}
