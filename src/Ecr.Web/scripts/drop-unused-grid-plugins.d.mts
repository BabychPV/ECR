export declare const RevoGridPluginsModule: RegExp;
export declare const UnusedGridPlugins: Readonly<Record<string, string>>;
export declare function dropUnusedGridPlugins(code: string): string;
export declare const RevoGridHelpersModule: RegExp;
export declare function dropDeepLookup(code: string): string;
export declare const IdleGridPlugins: { readonly GroupingRowPlugin: { readonly option: string; readonly start: string } };
