# One catalogue of "what the system has"

Used by the script editor (F400) and the dataset editor (F399). It **describes**, it never gives values.

**Why one.** Today the same question is answered in five places, each knowing a part (read in code): `GetScriptTablesHandler` (tables of live template versions), `GetExpressionMetadataHandler` with `ISourceDocumentValues.ListSourceTemplatesAsync` (sources of DOCVALUE), `rpt.usp_DescribeDatasetSource` / `usp_DescribeDatasetJoin` (columns of views), `DatasetCalcSubject` (PI calculations), registry definitions and `SystemRegistries` roles. Permits and gas are known to neither editor as what they are.

## One entry

| Field | Meaning |
|---|---|
| `address` | stable, by codes: `template/T/S/TAB`, `registry/R`, `permit/TYPE`, `permit/TYPE/TAB`, `gas/composition`, `pi/STREAM`, `result/METHODOLOGY` |
| `names` | en / ru / kz, from the definition; the code if a name is missing |
| `fields` | code, names, type, unit, link to another entry, month number and month name |
| `grain` | what one row is ("a component of a variant of a flow") and the keys that make it single |
| `time` | `month` (documents, PI), `in force from..to` (permits, dated registries), `none` |
| `links` | to other entries, each **one** or **many**: the multiplication is known before anything is counted |
| `use` | for script and for dataset: `yes`, or `no` with a reason and what to do ("a column of the type Calculated: read the result of the methodology instead") |

Sources, all existing: `IMetadataCache` snapshots of published template versions; `cfg.RegistryDef`/`RegistryFieldDef`; `cfg.PermitTypeDef`/`PermitTypeTable` (the registries behind a permit are shown as the permit, not twice); gas by **role** (`gas.stream`, `gas.case`, `gas.composition`, `gas.component` of `SystemRegistryRoles`), never by code; `calc.CalcSubject` with its columns; outputs of published methodologies.

## Shape

`ISystemCatalogue` (Ecr.Application): `Find(text, kinds, for, page)`, `Describe(addresses)`, `Resolve(names used in a text)`. One controller, `GET /api/v1/catalogue` and `POST /api/v1/catalogue/describe` (a set of addresses, at most 50).
- **In sets.** `Describe` of 50 addresses = the same commands as of one, at most one per kind of source (6). To be held by a command-count test.
- **Cached** by the revision the metadata cache already has, with a limit on entries (`CacheLifetimes`); a change of a definition is seen after the revision window.
- **Lists end.** 50 per page, "N more, type to narrow". Entries of registries (a permit number, a flow) are searched on the server, 20 at a time, only by those who may see the registry; they are the only thing taken from data.
- **Rights.** A name the person may not see is absent; the count says "some are not shown to you". Nothing of the calculation depends on it.
- **New kind of thing** = one provider class and its texts; neither editor changes.

Both editors keep the **address by codes** in what they save (as scripts and datasets do today); a renamed or retired thing is found by the uses each writes at publication.

**Portion** (F400 portion 3; read only, no migration, needs no other portion; the editor of F399, its portion 6, cannot start without it): about 700 lines with tests. Red test: `SystemCatalogueTests.A_permit_table_is_described_once_with_its_grain_and_links`. Way back: nothing stored, remove the controller; the old endpoints stay until both editors have moved.

## What a script still cannot address through the catalogue

Portion 3 describes definitions. These names are not in it; what the old endpoints of the editor give stays until the portion named here has brought it.

| Name in a script | Brought by F400 portion | Until then |
|---|---|---|
| header fields of a document (`header.X`) | 7 | refused by the compiler (`headerNotAvailable`) |
| fixed rows of a table | 4 offers them, 10 reads them in another document | `DOCVALUE` with the code of the row, typed by hand |
| `Name[m]` and aliases of months | 4 | `GetScriptTablesHandler` (`monthName`, `monthAliases`) |
| constants, formulas, arguments and functions of the methodology itself | 4 | the outline of the script and `GetExpressionMetadataHandler` |
| entries of a registry, found by a part of the text | 4 (20 at a time, by the rights of the registry) | the search of the registry itself |
| `permit(…)`, `registry(…)`, `gas(…)` by address | 5 | the code of the registry behind it (`registryCode`) in `REGSUM`, `REGFIND` |
| results of a methodology in another document | 11 | not readable |
