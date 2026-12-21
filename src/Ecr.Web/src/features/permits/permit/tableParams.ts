/*
 * Address parameters of the table tab — apart from `TableTab.tsx`: the permit page clears `?panel=` when the tab changes,
 * while the table tab itself travels as a separate chunk (route budget `PermitPage`, D-132).
 */

/** Address parameter of the open drawer: `<table code>:<row id>` or `<table code>:__new`. */
export const PanelParam = 'panel';
export const NewRowId = '__new';
