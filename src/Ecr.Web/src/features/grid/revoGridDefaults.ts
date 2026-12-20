/**
 * Shared defaults of every `<RevoGrid>` grid (the document grid and the check stands).
 *
 * ✎ Human decision 24.11 ("remove this attribute too"): the "RevoGrid" mark under the grid (link
 * rv-grid.com/guide/attribution, "Made with ❤ by Revolist OU Team") is removed by the library's standard property
 * `hideAttribution` (@revolist/revogrid 4.11, MIT licence — modification and use without restrictions), not by CSS.
 * ⚠ A comment in the library types asks to hide the mark only with a Pro subscription — this is a request, not a condition of the MIT licence.
 */
export const RevoGridDefaults = { hideAttribution: true } as const;
