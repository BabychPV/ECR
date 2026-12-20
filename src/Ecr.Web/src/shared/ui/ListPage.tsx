import type { JSX, ReactNode } from 'react';
import { Box, Stack } from '@mantine/core';
import { PageHeader, type PageHeaderProps } from '@/shared/ui/PageHeader';
import { DetailDrawer, type DetailDrawerProps } from '@/shared/ui/DetailDrawer';
import { StatStrip, type StatStripProps } from '@/shared/ui/StatStrip';
import { hasContent } from '@/shared/ui/TwoLine';

/**
 * `ListPage` - the SINGLE template for a list page (`KIT.md` §1.5 and §3, directive
 * №15 §2, layer 3: «`PageHeader + StatStrip? + FilterBar + DataTable +
 * DetailDrawer` - 12 of 20 screens are assembled from it»).
 *
 * ⛔ **`FilterBar` and `DataTable` are NOT imported here - they come
 * as props.** Two reasons, and both are independent:
 *
 *  1. Both components are written by a PARALLEL branch of the same step `UI-06` and are not yet in
 *     `main`. Importing would make this PR unbuildable until the neighbouring one is
 *     merged - i.e. two branches overlapping in the «Files to write» column
 *     (CLAUDE.md §1 forbids exactly this).
 *  2. It is also more correct on the merits: the template COMPOSES and does not know concrete
 *     implementations. A list inside a tab (`screens-ops.js:177`) puts under the
 *     strip not a `DataTable` but its own content; a page with two tables is also
 *     assembled by this same template. By hard-wiring the `DataTableProps` types into
 *     the signature we would make these cases impossible without editing the template.
 *
 * ⚠ `PageHeader`, `StatStrip` and `DetailDrawer` are, on the contrary, imported:
 * the first and third are already in `main`, the second is in this same PR. The difference is not taste:
 * the template is RESPONSIBLE for there being exactly one header, the strip not being drawn without
 * metrics (`D15-06`), and the drawer being closed by default (`L2`) - this
 * cannot be promised by accepting ready-made nodes.
 */
export interface ListPageProps {
  /** Page header. Exactly one `primary` action - guarded by `L1` on the screen. */
  readonly header: PageHeaderProps;

  /**
   * Metrics above the list. None - no strip (`D15-06`).
   *
   * ⚠ The `StatStrip` PROPS, not a ready node: otherwise a page could
   * put anything here, and the `L4` limit («≤ 4 numbers») would stop
   * being checked by the template's type.
   */
  readonly stats?: StatStripProps | undefined;

  /**
   * The filter row - a node (the neighbouring branch's `FilterBar`).
   *
   * ⛔ `D15-06`: an empty node gets neither a wrapper nor padding.
   */
  readonly filters?: ReactNode;

  /** The list: a table or another view together with its states. */
  readonly table: ReactNode;

  /**
   * The row details drawer.
   *
   * ⛔ `L2`: it is CLOSED by default, and this is not a setting - there is
   * simply no prop to open it. Openness is determined by `?panel=` in
   * the address (`DetailDrawer`), i.e. after an ordinary page render
   * there are no details on screen.
   */
  readonly detail?: DetailDrawerProps | undefined;

  /** Additional content under the list (pagination, summary, note). */
  readonly children?: ReactNode;

  /**
   * The list body wrapper (metrics, filters, table) - e.g. the `ListTabs` tabs on the tasks screen.
   *
   * ⚠ A function, not ready tabs: the template does not import `Tabs`, so pages without tabs do not pay for them in the size
   * of their route (`D-132`). The header and details drawer stay OUTSIDE the wrapper.
   */
  readonly wrapList?: ((list: ReactNode) => ReactNode) | undefined;
}

/**
 * The list page template.
 *
 * ⛔ There is no own `<main>` here: it is drawn by `AppLayout` (`AppShell.Main`,
 * `id=MainContentId`, the skip-link leads there too). A second `main` on a page is
 * a `landmark-no-duplicate-main` violation, i.e. a red `a11y` in both themes.
 */
export function ListPage({
  header,
  stats,
  filters,
  table,
  detail,
  children,
  wrapList,
}: ListPageProps): JSX.Element {
  const list = (
    <>
      {/* `D15-06`: no metrics - no strip. */}
      {stats !== undefined && <StatStrip {...stats} />}

      {/* `D15-06`: no filters - no empty row above the table either. */}
      {hasContent(filters) && <Box data-list-filters="">{filters}</Box>}

      <Box data-list-table="">{table}</Box>

      {hasContent(children) && <Box data-list-footer="">{children}</Box>}
    </>
  );

  return (
    <Stack gap="md" data-list-page="">
      <PageHeader {...header} />

      {wrapList === undefined ? list : wrapList(list)}

      {/*
       * ⛔ The drawer is LAST in the markup and closed: `DetailDrawer` draws content
       * only when `?panel=` matches `panelId`. Without the parameter in the address
       * `queryByRole('complementary')` (like `role="dialog"`) gives `null` -
       * exactly what `L2` requires.
       */}
      {detail !== undefined && <DetailDrawer {...detail} />}
    </Stack>
  );
}
