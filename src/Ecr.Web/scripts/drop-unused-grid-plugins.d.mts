export declare const RevoGridPluginsModule: RegExp;
export declare const UnusedGridPlugins: Readonly<Record<string, string>>;
export declare function dropUnusedGridPlugins(code: string): string;
interface IdleGridPlugin {
  readonly option: string;
  readonly start: string;
  /** The library calls `start` for every grid: it refuses only with the property. */
  readonly always?: boolean;
}
export declare const IdleGridPlugins: { readonly GroupingRowPlugin: IdleGridPlugin; readonly RowResizePlugin: IdleGridPlugin };
