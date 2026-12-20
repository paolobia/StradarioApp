# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

StradarioApp is a cross-platform (Linux/Windows) C# desktop app that builds
cartographic *stradari* (page-based street atlases) from OpenStreetMap tiles.
The user pans/zooms an interactive OSM map, drops rectangular "pages" covering
areas of interest, and exports a multi-page PDF atlas. Projects are saved as
JSON `.stradario` files. Comments and UI strings are in Italian.

## Commands

```bash
dotnet restore
dotnet run                 # build + launch the Avalonia desktop app
dotnet build               # compile only

# Self-contained publish (bundles the .NET runtime, no install needed on target)
dotnet publish -c Release -r linux-x64 --self-contained true -o ./publish/linux
dotnet publish -c Release -r win-x64   --self-contained true -o ./publish/win

# Single-file framework-dependent publish (smaller, ~10-11 MB; target machine
# needs the .NET 10 Runtime installed) — used for the GitHub Release assets
dotnet publish -c Release -r linux-x64 --self-contained false \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./publish/linux
dotnet publish -c Release -r win-x64   --self-contained false \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./publish/win
```

- **REGOLA release**: ad ogni release (o beta) rigenerare SEMPRE anche
  `publish/linux/StradarioApp` (comando single-file framework-dependent
  sopra, `-o ./publish/linux`), oltre agli zip per GitHub — è l'eseguibile
  che l'utente usa in locale e non deve restare indietro di versione.
- Requires the **.NET 10 SDK**.
- There is **no test suite** and no linter configured — verification is by
  running the app.
- `cities500.csv` (GeoNames, ~24 MB) is looked for at repo root/executable
  folder/`~` first (`CityDatabase.SearchPaths`); if not found anywhere,
  `CityDatabase.DownloadAndExtract` downloads the official
  `cities500.zip` from `download.geonames.org` automatically and caches the
  extracted raw dump under `%AppData%/StradarioApp/cities500.txt` (Linux:
  `~/.config/StradarioApp`) — the user never has to go fetch the file by
  hand. Only if the download itself fails (no network, server down) does
  city-name lookup degrade silently to empty results, same as the old
  "file not found" behavior. Deliberately excluded from the GitHub Release
  zips (size) — noted in the release description instead.
- GitHub Releases (`gh release create <tag> <zips> --repo paolobia/StradarioApp`)
  host the single-file builds as downloadable zips; `./publish/` is
  gitignored, so these binaries never go into the git history itself.

## Architecture

The app has no MVVM/binding framework — it's a code-behind Avalonia app where
`MainWindow` owns all state and wires everything together directly.

**Layers:**
- `Program.cs` — Avalonia entry point. Registers `FontResolver` and kicks off
  background `CityDatabase.EnsureLoaded()` *before* the UI starts. Forces the
  Light theme (dark mode makes white-on-gray text unreadable).
- `Models/StradarioModels.cs` — all data types. `StradarioProject` (the
  serialized root: settings + `List<MapPage>` + saved view center/zoom) →
  `StradarioSettings` (page size, orientation, DPI, scale, tile server URL) and
  `MapPage` (id, label, `GeoRect` bounds). `StradarioSettings` also computes the
  physical→geographic conversions (`GetPageWidthKm`, scale denominators).
  `MapScale` covers 16 values (1:1.000 up to 1:1.000.000 — the standard set
  used by printed street/road atlases); **new values must always be appended
  at the end of the enum, never inserted/reordered**, because Newtonsoft
  serializes enums as plain integers and `.stradario` files persist that
  numeric index — reordering would silently change the scale of previously
  saved projects. `StradarioSettings.TileServerApiKey`/`GroqApiKey` are
  `[JsonIgnore]`: they're user/account credentials, not document parameters,
  so they're never written into `.stradario` (which may be shared/versioned)
  — only into `AppPreferencesService`'s global preferences file, reapplied to
  every project via `MainWindow.ApplyGlobalPreferences`.
- `Services/` — stateless/utility logic (see below).
- `UI/` — Avalonia windows and the custom Skia canvas control.

**Key architectural facts worth knowing before editing:**

- **Skia-on-Avalonia rendering is custom.** There is no `SkiaSharp.Views.Avalonia`
  package. `UI/MapCanvas.cs` subclasses Avalonia `Control`, overrides `Render`,
  and reaches the native `SKCanvas` via `ISkiaSharpApiLeaseFeature` inside an
  `ICustomDrawOperation`. It re-posts `InvalidateVisual()` every frame so async
  tiles animate in. All map drawing goes through the `PaintSkia` event →
  `MapRenderer.RenderMap`.

- **Coordinate math lives entirely in `Services/GeoUtils.cs`** and uses the OSM
  Web Mercator "tile units" convention (256 px tiles, `2^zoom`). `GeoToPixel` /
  `PixelToGeo` convert screen↔geo against the current view. `CalcOptimalZoom`
  picks the OSM zoom for a print scale using a **fixed 96 DPI** reference (the
  print DPI does not affect tile zoom). `CalcPageBounds` turns a click center +
  settings into a page's `GeoRect`. Any new geographic calculation belongs here.
  **`GetPageWidthKm`/`GetPageHeightKm` (hence `CalcPageBounds`/`MapPage.
  GeoBounds`) are based on the area actually printed INSIDE the page borders**
  (`pageMm - 2 × StradarioSettings.BorderMarginMm`), not the full sheet —
  `BorderMarginMm` (15mm) lives in `StradarioSettings`, not `PdfGenerator`,
  specifically so both share the one constant; `PdfGenerator`'s own
  `BorderMarginMm` is now just `= StradarioSettings.BorderMarginMm`. A real
  bug motivated this: `GeoBounds` used to be computed from the FULL sheet
  width while `PdfGenerator` always rendered the map only in the inner area
  (border margin excluded) — the two numbers silently drifted apart (e.g.
  21 km vs the 18 km actually printed, A4@1:100.000), so a route point that
  fell inside a page's `GeoBounds` rectangle on the overview page could
  render as cut off / off-canvas (route label clipped mid-word) on that
  same page's own map. User's explicit choice between the two possible
  fixes (render full-bleed under the borders vs. shrink `GeoBounds` to the
  inner area): shrink `GeoBounds` — borders stay pixel-identical, the
  configured scale is now honored exactly for the area really printed
  inside them, at the cost of each page covering slightly less real-world
  ground at a given scale (needs more pages to cover the same total area
  than before). Only affects pages created after this fix — `GeoBounds` is
  persisted per-page in `.stradario`, not recomputed from settings on load,
  so already-placed pages in existing projects are untouched.

- **Two independent tile fetchers.** `MapRenderer` fetches tiles for the
  on-screen map (in-memory `TileCache`, 512-tile cap that clears wholesale,
  8 s per-tile timeout, failures never cached so they retry next frame).
  `PdfGenerator` has its *own* HttpClient and tile logic for high-res export —
  changes to tile handling usually need to be made in both places. Both send a
  `StradarioApp/1.0 (educational use)` User-Agent (required by OSM policy).

- **Fractional zoom always rounds up (`Ceiling`), never down, when picking
  which raster tile level to fetch** (`MapRenderer.RenderMap`). Tiles only
  exist at integer OSM zoom levels; the on-screen zoom moves in 0.5 steps
  (scroll wheel) and can land on a fractional value. Rounding down and
  upscaling the tile bitmap to match looks pixelated/grainy; rounding up and
  downscaling stays sharp. A high-`SKFilterQuality` paint is also used for
  `DrawBitmap` to smooth the (now always ≤1×) residual scale factor. Page/POI
  positioning math is unaffected — `GeoUtils.GeoToPixel` still uses the exact
  fractional `zoom`, only the tile-fetch level changed.

- **PDF layout ordering.** `PdfGenerator.SortPages` groups pages into rows by
  latitude (40% page-height tolerance), rows north→south, columns west→east.
  Page numbering is dynamic: if the project has POI groups, `DrawPoiListPages`
  emits one or more gazetteer pages first (paginated automatically), followed
  by the index page, then the overview page, then the map pages — so map page
  numbers start at `poiPageCount + 3`. Each map page draws N/S/E/O neighbor
  references in its borders, and the scale bar is drawn in the south border
  strip (below the map, not overlaid on it).

- **"Dove sono" nelle intestazioni di giornata del Piano di viaggio**
  (`Services/DayLocation`): "Giovedì 28/01/2027   Kaohsiung - Taiwan". Scelta
  dell'utente: conta dove si DORME (POI con icona Hotel, `DateStart <= giorno
  < DateEnd`), anche nei giorni di spostamento; senza hotel, l'ultima posizione
  datata del giorno. La città viene da `CityDatabase.FindMainCity` (nomi e
  nazione in inglese, come GeoNames). Se la descrizione dell'hotel inizia con
  un testo in grassetto, quello sostituisce il nome della città (tagliato al
  primo " - "): nessun campo nuovo nel `.stradario`.

- **Schizzo del giorno nel Piano di viaggio** (`Services/DayMapSketch`):
  in alto a destra di ogni giornata, vettoriale, solo linee dei percorsi e
  punti numerati (stessi numeri accanto alle tappe in elenco), fondo bianco
  senza tile: scelta dell'utente. Il testo va a capo prima del disegno. Punti
  a oltre 150 km dall'hotel di quella notte restano fuori.

- **"Genera PDF" previews before asking where to save.** `OnGeneratePdf` in
  `UI/MainWindow` no longer asks for a destination path upfront: it renders
  straight to a temp file (`Path.GetTempPath()`), opens it in the OS default
  PDF viewer (`Process.Start(..., UseShellExecute = true)`), then shows a
  small "💾 Salva / ✕ Chiudi" dialog (`ShowPdfPreviewDialog`) — Salva prompts
  for a destination and copies the temp file there, Chiudi just discards it.
  The temp file is deleted in both cases once the dialog closes.

- **POI groups.** `Models/StradarioModels.cs` defines `PoiGroup`/`PoiItem`
  (label, description, icon, color), stored in `StradarioProject.PoiGroups`
  and managed inline from the left-panel navigation tree in `UI/MainWindow`
  (`UI/PoiManagerWindow` is a leftover standalone dialog, currently unused —
  don't trust it as the entry point). All icon rendering goes through
  `Services/PoiIconRenderer` (pure SkiaSharp vector shapes, no text/emoji
  glyphs) so the same pin renders identically on the interactive map
  (`MapRenderer.DrawPois`), on the printed page bitmaps
  (`PdfGenerator.DrawPoisOnBitmap`), and as an embedded PNG in exported KMZ
  files. A pin's color depends only on its `PoiIconType`
  (`PoiIconRenderer.ColorFor`), never on the group/route `ColorHex`; the
  color argument of `Draw` is just an override (B/N printing). `Services/PoiService` handles KMZ import/export (KML `<Folder>` =
  group, `<Placemark>` = POI) using only the .NET SDK's
  `System.IO.Compression`/`System.Xml.Linq` — no extra NuGet package. Both
  `ImportKmzAsync` methods (`PoiService`/`PercorsoService`) accept a plain
  uncompressed `.kml` as well as a zipped `.kmz`, via the shared
  `Services/KmlIo.LoadDocument` (zip "PK" / gzip `1F 8B` / raw XML
  detection). It parses with `XDocument.Load` over a `Stream` rather than a
  pre-decoded string, so BOM and non-UTF-8 encoding declarations are handled
  by the XML reader itself instead of assuming UTF-8 — the previous
  hand-rolled `Encoding.UTF8.GetString` + `XDocument.Parse(string)` approach
  broke ("Root element is missing"/"Data at the root level is invalid") on
  real-world KML exports with a UTF-8 BOM. A lenient fallback (reparse from
  the first `<` in the text) covers stray preambles that even `Load` rejects.
  New POI can also be dropped directly on the interactive map: the group's
  "➕" icon enters `_addPoiMode` (`_addPoiTargetGroup` holds the target
  group), and the next map click places the POI immediately at the clicked
  lon/lat with no dialog — it gets an auto-generated label `POI<n>`
  (`GetNextPoiLabelNumber` in `MainWindow`, based on the highest `POI<n>`
  label already used in the project, so deleted numbers aren't reused);
  right-click or Escape cancels the mode. Use the group's "✏" edit action
  on the item afterwards (`UI/PoiItemEditWindow`) to rename/describe it.
  Existing POI can be repositioned by dragging their marker directly on the
  map — no prior selection needed, just press-drag-release on the pin
  (hit-tested by pixel radius, `FindPoiAtPoint`/`PoiHitRadiusPx` in
  `MainWindow`).

- **POI search (`Services/PoiSearchService`) is category-first, not
  keyword-first.** The category is always chosen from the toolbar combo
  (`PoiSearchService.AllCategories`, an Overpass tag lookup) — never
  inferred from free text, so there's no ambiguity between "a category
  name typed as text" and "a name/refinement typed as text". The combo has
  no "any category" entry; it defaults to the last category actually used
  in a search, persisted via `AppPreferencesService.SaveLastPoiCategory`/
  `LoadLastPoiCategory` (falls back to "ristoranti" the very first time).
  Typed text is always a refinement *within* the chosen category
  (`MainWindow.OnPoiSearchAsync`): `PoiSearchService.SearchCategoryAsync`
  (or the offline equivalent, `PoiOfflineDatabase.SearchCategory`) always
  fetches the FULL unfiltered category list for the area first — typed
  text is applied afterward, client-side, in `MainWindow.RunCategorySearchAsync`,
  combining TWO independent scoring channels rather than one falling back
  to the other:
  1. **AI** (`PoiSearchService.FilterAndScoreByQueryAsync`, only if a Groq
     API key is configured): asks an LLM to pick which of the candidates
     satisfy a constraint a literal filter can't express (e.g. category
     "stazioni ferroviarie" + text "della linea firenze bologna" — no
     station is literally named that, but the model can recognize which
     ones belong to that line), returning a 0-100 confidence + a one-line
     reason (`Result.Confidence`/`Motivo`) per selected candidate. Every
     result is by definition a real OSM point — the model only narrows an
     existing list, it never proposes places from its own knowledge.
  2. **Local score** (`PoiSearchService.ComputeLocalMatchScore`, offline,
     always computed when there's typed text, unconditionally — not only
     when the AI is unavailable): each word of the typed text scores
     `100/n_words` if found in the candidate's name, else `50/n_words` if
     found only in its other OSM tags (`Result.Details`), else 0. Exists
     specifically so a real text match still surfaces the POI when the AI
     channel can't be reached for reasons that have nothing to do with
     query quality — no network, no Groq key configured, daily Groq
     credits exhausted, a flaky response.

  The two channels are merged by matching candidates on `(Lon, Lat,
  DisplayName)` (both trace back to the same unfiltered candidate list, so
  this key is stable across both paths): a candidate scored by only one
  channel keeps that score; scored by both, the higher of the two wins
  (`Confidence` field) — `results.Count == 0` after merging behaves exactly
  like "no results" always did. This replaced an earlier design where the
  AI was a fallback tried only after a literal substring filter found
  nothing (`FilterCandidatesByQueryAsync`, no scoring, binary include/
  exclude) — and, further back, a 3-phase natural-language design (LLM
  proposes places from world knowledge → verify each against OSM → rank)
  that showed green/red markers for confirmed/unconfirmed guesses; that
  whole hypothesis-and-verify flow, and its `Result.Verified`/`Description`
  fields and marker coloring in `MainWindow`, are gone.

- **The category combo has two "special" entries pinned at the top**
  (`PoiSearchService.SentinelCategoryKey`/`AddressSearchValue`/
  `CitySearchValue`, prepended to `AllCategories` so the combo index stays
  1:1 with it — `GetSelectedCategoryFilter` needs no special-casing): "Ricerca
  un indirizzo" and "Ricerca una città (anche parziale)". Both bypass
  `RunCategorySearchAsync` entirely (no Overpass tag involved) and are
  dispatched straight from `OnPoiSearchAsync`:
  - **Indirizzo** → `MainWindow.RunAddressSearchAsync` →
    `PoiSearchService.SearchAddressAsync` (Nominatim `/search`, `limit`
    results, `viewbox` as a *hint* not a hard filter — a fully-written
    address can legitimately be outside the current view). Text is
    mandatory (watermark says so); recenters the map on the top (most
    relevant) result, same rule as the existing "a `<place>`" geocoding
    branch, otherwise found markers could land off-screen and look like
    "no results".
  - **Città** → `MainWindow.RunCitySearchAsync` → `CityDatabase.SearchByName`
    (local, no network) when text is given, but **text is optional here**
    (unlike address search) — empty text instead calls
    `CityDatabase.FindTopCities(viewBounds, CitiesInViewMax=30)`, i.e. "show
    me the cities already visible", and in that branch the map is *not*
    recentered (results are already on-screen). `UpdatePoiSearchWatermark`
    keeps the textbox hint in sync with whichever of the three modes
    (category / address / city) is selected.

- **The 43 built-in categories (`PoiSearchService.Categories`, plain-text
  `key=value` list also kept in `CategoriePOI.txt` at the repo root for
  quick reference/documentation — regenerate it by hand if `Categories`
  changes, it's not read by the app) can be extended by the user** from
  Settings ("⚙ Impostazioni" → tab "Categorie POI",
  `UI/SettingsWindow.BuildCategoriesTab`): a small form (etichetta +
  tag OSM `key`/`value`) appends a custom entry, always after the built-ins
  in the combo, never editable/removable except via its own 🗑. Persisted
  globally (not per-project, same rationale as the API keys) in
  `AppPreferencesService.CustomPoiCategories`/`LoadCustomPoiCategories`/
  `SaveCustomPoiCategories`. `PoiSearchService.SetCustomCategories` holds
  them in a static list merged into `AllCategories`/`TryMatchCategory`
  (keyword-matched by their own label, no separate synonyms list) —
  `MainWindow`'s constructor calls it once at startup (before
  `InitializeComponent`, which already builds the combo reading
  `AllCategories`) and `OnOpenSettings` calls it again after a confirmed
  edit, followed by `RefreshCategoryCombo` to rebuild the combo's
  `ItemsSource` in place (trying to keep the current selection by label)
  instead of requiring an app restart.

- **`CityDatabase.SearchByName` matches through a small curated
  Italian→GeoNames alias table** (`CityAliases`, ~28 entries: major Italian
  cities + well-known world capitals). GeoNames often stores the English
  exonym as a city's canonical `name` (Firenze→"Florence", Roma→"Rome",
  Milano→"Milan", Napoli→"Naples"...) — a literal substring search for
  "firen" would otherwise only ever match minor places like "Firenzuola"
  and never find Florence itself. Not a general translation layer: it's a
  hand-picked list for the realistic common cases, explicitly *not* meant
  to grow indefinitely — see the TODO note in the same file about a future
  GeoNames-`alternateNames`-based approach if the app ever goes properly
  multi-language (UI strings, not just this search).

- **Category search (`RunCategorySearchAsync`) clamps an over-wide view
  instead of just refusing.** If the visualized area exceeds
  `MainWindow.MaxCategorySearchDegrees` (3°) on either side (e.g. "vedo
  tutta la Toscana e il Lazio" at a very small zoom), it used to just show
  an easy-to-miss status message and return nothing. Now it silently
  restricts the Overpass query to a box centered on the current view
  center — so a search always returns *something* useful, with an explicit
  note (both in the initial "cerco..." message and in the final result
  count) that the area was restricted. **Width and height are clamped to
  3° independently** (`Math.Min(viewBounds.Width, MaxCategorySearchDegrees)`,
  same for height), never forced to the same fixed 3°×3° square: an
  earlier version always produced a square whenever *either* dimension
  exceeded 3°, which — since the screen is virtually never square — meant
  the un-exceeded dimension (typically height, on a wide monitor) got
  silently inflated up to 3° too. A point well inside the visible screen
  (e.g. ~1.3° from center) could then appear included at one zoom level
  and disappear at the very next 0.1 zoom step, purely because *width*
  crossed the 3° threshold and the clamp's forced height snapped back down
  to the real (smaller) screen height — a real user report ("cambio lo
  zoom anche di poco e un punto nel mezzo sparisce", noticed searching
  monuments in China, where wide-area views are common) reproduced and
  confirmed with a standalone Python simulation of the exact Web Mercator
  math before fixing. `PoiSearchService.CategoryResultCap`
  (now `5000`, was `200`) is a safety valve against pathological responses,
  not a normal usage limit anymore — a dense category like "caffetterie" in
  a big city should return everything real, not an arbitrary subset.

- **Every category/address/city search runs inside `UI/PoiSearchLogWindow`**,
  a small non-modal-in-spirit dialog opened at the start of
  `OnPoiSearchAsync` (Invio or the search icon's second click) showing a
  timestamped, ever-growing log of what's happening right now (area
  clamped? querying Overpass? asking Groq? geocoding?) instead of a single
  transient status-bar line. One button, "Annulla" (the window's own X
  behaves the same way — there's no second way to close it manually): both
  request cancellation via a `CancellationTokenSource` threaded through
  every awaited call (`PoiSearchService.*Async`'s `onProgress`/`ct`
  parameters) and close the window immediately. On success/error/
  cancellation the window is closed *programmatically*
  (`CloseProgrammatically`, which skips the Closing handler's
  cancel-on-close logic) only once the whole operation has actually
  finished — never before results are already placed on the map.
  **Exception: while specifically waiting on the Groq call** in a category
  search with typed text (`RunCategorySearchAsync`), the button relabels to
  "OK" (`PoiSearchLogWindow.EnterAiWaitPhase`/`ExitAiWaitPhase`) and
  clicking it fires `SkipAiRequested` instead of `CancelRequested` — this
  cancels only a second, linked `aiCts` (`CancellationTokenSource.
  CreateLinkedTokenSource(cts.Token)` in `OnPoiSearchAsync`), NOT the main
  `cts`, so the window stays open and the search proceeds using only the
  local match score (`PoiSearchService.ComputeLocalMatchScore`) on the
  candidates already fetched, instead of throwing everything away — the
  user asked specifically to still see whatever was already found rather
  than get nothing just because Groq was slow/unreachable. The window's own
  X still means a full cancel regardless of this phase. `ct.
  IsCancellationRequested` (the outer token, unaffected by an `aiCts`-only
  cancel since a linked source only inherits cancellation *from* its parent,
  never propagates back to it) is what `RunCategorySearchAsync` checks to
  tell a real cancel apart from an AI-only skip inside the `catch
  (OperationCanceledException)` around the Groq call.

- **`Services/GroqClient`** now backs only `FilterAndScoreByQueryAsync`
  above (`CompoundModel`/web-search-integrated calls were removed along
  with the hypothesis-generation flow). Every request/response is logged
  via `Services/DebugLog` (append-only file in
  `%AppData%/StradarioApp/debug.log` or the Linux equivalent,
  `Environment.SpecialFolder.ApplicationData`) — added after a remote user
  hit a hard-to-diagnose `413 Request Entity Too Large`; `Debug.WriteLine`
  is invisible outside an IDE/Debug build, so it couldn't have been used to
  get that diagnosis from a bug report.

- **Offline POI database, as an alternative to live Overpass search.**
  `Services/PoiOfflineDatabase` reads per-continent CSV files (id, lat, lon,
  name, `key=value;...` tags — same serialization as `PoiSearchService.
  BuildOsmTagsString`) produced by the separate `osm/OsmExtractor` console
  tool (see `osm/CLAUDE.md`: pre-filters a Geofabrik `.osm.pbf` planet
  extract with the external `osmium tags-filter` tool down to a much
  smaller file — only elements matching one of `osm/OsmExtractor/
  CategoriePOI.txt`'s 43 categories, ~40× smaller for Europe — then streams
  that with `OsmSharp`, one CSV per category; `Node`s directly, plus
  `Way`s — polygon POI like large monuments/buildings/airports — via a
  bounding-box centroid computed in one extra pass over the same small
  filtered file, see `osm/CLAUDE.md` for why `Relation`s are still not
  covered). **A real incident worth remembering**: the CSV writers open in
  append mode by design (so re-running the extractor for a *different*
  continent accumulates into the same category files) — but re-running it
  for the *same* continent without first clearing `osm_data/csv/<continent>/`
  silently duplicates every previously-written `Node` (not `Way`s, those
  were new). This actually happened and corrupted an entire published data
  release before a spot-check (row count vs. distinct-ID count) caught it —
  `Main` now warns and waits for Enter if it finds non-empty CSVs in the
  target folder before starting, but the real safeguard is still to clear
  that folder first when re-running the same continent. CSVs are zipped per continent (`PoiOfflineDatabase.Continents`:
  africa/antarctica/asia/australia-oceania/central-america/europe/
  north-america/south-america) and published to a **separate** GitHub
  Release tagged `osm-data-<date>` (`DataTagPrefix`, deliberately distinct
  from the app's own `v1.0.x` version tags read by `UpdateChecker`, so the
  two release streams never get confused scrolling the repo's release
  list). Same `BaseSearchDirs` lookup family as `CityDatabase`'s
  `cities500.csv` (repo root / executable folder / `~`, under
  `osm_data/csv/<continente>/`) plus an `AppData` download cache — but
  **no silent automatic download**: continents are large (up to ~320 MB
  for Europe), so fetching one is always an explicit action from
  Settings → "Database POI offline" (`UI/SettingsWindow.BuildOfflineDataTab`,
  one row per continent with status — not downloaded / local version /
  update available — and a download/update button). The button is never
  disabled even when already at the latest known version — clicking it
  always re-downloads/re-extracts unconditionally
  (`PoiOfflineDatabase.DownloadContinentAsync` has no "already current, skip"
  guard) — but its label only said generic "Scarica" in that state too,
  same as "not downloaded", giving no visual hint that clicking does
  anything. Now labeled "Riscarica" specifically when up to date (still the
  same click handler/behavior), and `OnDownloadContinentAsync` re-derives
  the post-download label via `UpdateContinentRow` (using the last tag seen
  by `CheckOfflineDataUpdatesAsync`, cached in `_lastKnownDataTag`) instead
  of hardcoding "Scarica" after any successful download regardless of the
  resulting state. **Extraction now reports a real percentage**: the zip
  (~40 files, one per category) is extracted entry-by-entry
  (`ZipArchiveEntry.ExtractToFile` in a loop) instead of one blocking
  `ZipFile.ExtractToDirectory(...)` call, which had no progress callback at
  all and left the status stuck on a static "Estraggo..." with no way to
  tell a slow-but-working extraction from a hang. **Closing either window
  while a download/extraction is in flight is blocked outright**
  (`PoiOfflineDatabase.IsAnyDownloadInProgress`, an `Interlocked`-guarded
  counter incremented/decremented around the whole download+extract body):
  `SettingsWindow`'s `Closing` handler cancels the close and switches to the
  offline-data tab with a warning (covers OK, Annulla, and the window's own
  X, since `Closing` fires for all of them); `MainWindow.OnWindowClosing`
  checks the same flag before its usual unsaved-changes prompt. Closing the
  whole app mid-extraction would otherwise abandon a continent half-written
  on disk — silently truncated data, not just a lost download.
  `MainWindow.RunCategorySearchAsync` prefers this offline path over
  Overpass whenever `PoiOfflineDatabase.HasAnyLocalData()` is true (instant,
  no need to clamp an over-wide view since there's no public server to
  protect). **Overpass is never used as a fallback once any continent is
  downloaded, even when that specific area+category search comes back with
  zero offline hits** — an earlier version fell back to live Overpass in
  that case, but the user explicitly rejected it ("se ho il file NON VOGLIO
  MAI E POI MAI overpass"): a zero-result offline search now just reports
  zero results, on the reasoning that mixing in occasional live-Overpass
  results (indistinguishable in the UI from offline ones) breaks the
  guarantee that a downloaded continent means fully offline, predictable
  search. Overpass remains the only path when **no** continent has been
  downloaded at all (`HasAnyLocalData()` false).

  `PoiOfflineDatabase.SearchCategory`'s results now go through
  the same ASCII-only name/tag cleanup as the live path
  (`PoiSearchService.PickBestName`/`BuildOsmTagsString`, both changed from
  `private`/`JObject`-typed to `internal` and taking a plain
  `IReadOnlyDictionary<string, string>?` so both callers share one
  implementation) — before this fix, an offline hit showed the raw OSM
  `name`/tags untouched (no ASCII preference, no diacritic-preserving
  strip), while the same POI found live via Overpass would have been
  cleaned; the CSV's `;`-joined tag string is parsed into a dictionary
  (`name` reinserted from its own CSV column, since OsmExtractor keeps it
  out of the tags blob) before calling either method.
  **The earlier `Node`-only extraction was a real, user-visible gap, not
  just a performance shortcut**: a landmark mapped as a `way`/polygon (very
  common for large buildings) was invisible to the offline database no
  matter how the tags matched, in every city — confirmed on a real case:
  Xi'an's Bell Tower (钟楼) is correctly tagged `historic=monument` in OSM
  but mapped as way `254488435`, genuinely absent from
  `historic_monument.csv` for that reason alone, not an area/zoom or
  tagging problem, unlike Beijing's own `historic=monument` POIs in the
  same CSV (several mapped as nodes). This is exactly what the two-pass
  way/centroid extraction in `osm/OsmExtractor` (see `osm/CLAUDE.md`) now
  fixes — `Relation`s (multipolygon geometry, more complex to assemble
  correctly) remain the one still-unclosed gap. Because Overpass is no
  longer used as a silent fallback (see above), a POI still missing for
  this reason (or simply not yet re-downloaded with the new data) will
  just not appear, rather than quietly appearing via a live query — the
  data needs to actually be re-extracted/re-downloaded to close the gap,
  there's no compensating runtime behavior anymore.

- **Percorsi (routes).** `Models/StradarioModels.cs` defines `Percorso`
  (label, description, color, ordered `List<GeoPoint>`), stored flat in
  `StradarioProject.Percorsi` (no grouping — each route is its own entity)
  and managed from the same navigation tree as POI groups (branch
  "🥾 Percorsi" in `UI/MainWindow`). Creating one enters a draw mode
  (`_addRouteMode`/`_drawingRoute` in `MainWindow`): left-click appends a
  point, shift+click appends a final point and finishes immediately, and
  Enter (`FinishRouteDrawing`, bound in `OnMainWindowKeyDown`) confirms the
  points already placed without needing a final click at all — with no
  dialog — the route is added with an auto-generated label `PATH<n>`
  (`GetNextPercorsoLabelNumber`, same highest-number-used approach as POI
  labels); right-click undoes the last point (or exits the mode if empty),
  Escape cancels outright. Use the route's "✏" edit action afterwards
  (`UI/RouteEditWindow`) to rename/recolor/describe it or edit points
  manually. Existing route vertices can be repositioned by dragging them
  directly on the map, same pattern as POI
  (`FindRoutePointAtPoint`/`RoutePointHitRadiusPx`). Drawing/rendering is
  shared between the interactive map and the
  PDF via `Services/PercorsoRenderer.Draw`, which takes a geo→pixel
  projection delegate so the exact same code draws on both the on-screen
  `SKCanvas` (`MapRenderer`) and the high-res page bitmaps
  (`PdfGenerator.DrawRoutesOnBitmap`) — same pattern as `PoiIconRenderer`.
  The PDF overview page draws routes as vector `XGraphics` lines instead
  (it's compositing over a raster background, like the page rectangles are).
  `Services/PercorsoService` handles KMZ import/export (`<Folder>` +
  `<Placemark><LineString>`, with `<LineStyle><color>` in KML's `aabbggrr`
  order — converted to/from the app's `#RRGGBB`).

- **Import is a single toolbar action, not per-branch.** The nav tree's
  "Gruppi POI"/"Percorsi" branches only expose export (💾); import lives in
  the main toolbar ("📥 Importa KMZ/KML" → `OnImportKmzUnified` in
  `UI/MainWindow`), which reads the picked file's bytes once (via
  `ReadPickedFileBytesAsync` — see below) then runs both
  `PoiService.ImportKmz` and `PercorsoService.ImportKmz` against those same
  bytes and merges whatever each finds — a single file can legitimately
  contain POI Folders/waypoints, route LineStrings/tracks, or both, and each
  parser already ignores the shapes it doesn't understand.

- **Import also accepts GPX**, not just KML/KMZ. Both `PoiService.ImportKmz`
  and `PercorsoService.ImportKmz` branch on `root.Name.LocalName == "gpx"`
  after `KmlIo.LoadDocument` (GPX is XML too, so the same BOM/encoding-safe
  loader applies): `PoiService.ParseGpxWaypoints` reads `<wpt lat lon>` into
  one flat POI group (GPX has no folder concept), and
  `PercorsoService.ParseGpxRoutes` reads each `<trk>` (all its `<trkseg>`
  merged) and each `<rte>` as a separate route. The toolbar file picker
  filter includes `*.gpx` alongside `*.kmz`/`*.kml`.

- **Imported points in China are corrected from GCJ-02 to WGS84**
  (`Services/GcjTransform.cs`, applied inside `PoiService.ParsePlacemarks`/
  `ParseGpxWaypoints` and `PercorsoService.ParseKmlRoutes`/`ParseGpxRoutes`,
  right after parsing each raw lon/lat). Chinese mapping services
  (Amap/Gaode, Baidu and KML/GPX exports derived from them) are legally
  required to obfuscate coordinates with a deterministic offset ("Mars
  coordinates", GCJ-02) — up to several hundred meters — while OSM tiles
  (what this app renders) use true WGS84. `GcjTransform.Gcj02ToWgs84` is a
  no-op outside `GcjTransform.IsInChina`'s bounding box, so imports from
  the rest of the world are never altered; inside it, it inverts the
  (closed-form) WGS84→GCJ-02 formula via iterative bisection (no analytic
  inverse exists) to correct the point back to its real position.

- **Export applies the same correction symmetrically, in reverse.**
  `GcjTransform.Wgs84ToGcj02ForExport` (public wrapper around the already-
  existing private `Wgs84ToGcj02`, the closed-form direction used
  internally by the bisection above) converts a point's true WGS84
  coordinates (what the app stores internally) back to GCJ-02 right before
  writing it out, in every KMZ/KML/GPX coordinate written by
  `PoiService.BuildKmlDocument`/`ExportGpxAsync` and
  `PercorsoService.BuildKmlDocument`/`ExportGpxAsync`. Same no-op-outside-
  China guard as the import direction. Rationale: a POI/route imported from
  a Chinese source and corrected on the way in should, if exported again
  (e.g. to be reopened in a Chinese mapping app, which still expects
  GCJ-02), land back on its original "Mars" coordinates instead of drifting
  by the same few-hundred-meter offset in the opposite direction — verified
  with a real Beijing point (Tiananmen, WGS84 39.9055,116.3976 →
  exported GCJ-02 39.9069,116.4038, ~555 m offset, round-trip back to
  within 6 cm).

- **GCJ-02/WGS84 is never assumed silently for KML/KMZ — only for GPX.**
  The OGC KML 2.2 specification mandates WGS84 coordinates always, so
  import/export of `.kml`/`.kmz` never asks and never applies the GCJ-02
  correction (`GcjTransform.CorrectionEnabled` forced `false`). GPX has no
  such guarantee in practice (some Chinese apps reuse the GPX container
  with GCJ-02 data), so for `.gpx` only, `MainWindow.ImportFromFileAsync`/
  `OnExportKmz`/`OnExportPercorsiKmz`/`OnExportAll` ask via `AskYesNo`
  — default/primary button is **"Already WGS84"/"Keep WGS84"**, not
  "Apply correction": a KML/GPX being WGS84 is the norm, not the exception,
  and defaulting to "apply" corrupted at least one real WGS84 point placed
  by hand (see `DetectGcjHintFromFileName`, an escape hatch checking the
  file name for `wgs84`/`gcj02`/`gcj-02` to skip the question when it's
  unambiguous). `GcjTransform.ImportCorrectedCount`/`ExportConvertedCount`
  (reset via `ResetCounters()`) let the status bar report how many points
  were actually touched.

- **The China GCJ-02 ambiguity is NOT specific to imported data** — a POI
  typed/edited by hand can be affected too, if its source coordinate came
  from a Chinese map (including Google Maps, which by PRC regulation shows
  GCJ-02 for any point inside mainland China, unlike everywhere else in the
  world). Real case that shaped this design: a hand-entered coordinate for
  Xi'an's Bell Tower (钟楼), taken from Google Maps and believed to be
  WGS84, rendered ~700 m off; `GcjTransform.Gcj02ToWgs84` on it landed
  within ~4 m of OSM's own coordinate for the same landmark. Because of
  this, the manual "C→W"/"W→C" fix badges below are shown for **any** point
  falling inside `GcjTransform.IsInChina`'s bounding box regardless of how
  it was created (manual, search, or import) — provenance does not predict
  correctness, only geography is a reliable signal here.

- **Manual per-point GCJ-02 fix: "C→W"/"W→C" badges in the nav tree**
  (`DialogUi.MakeGcjBadgeButton`, 24×24 text badges matching
  `MakeTreeIconButton`'s size/transparent style, not a colored box). Shown
  next to a `PoiItem` (`MainWindow.BuildPoiItemLeaf`) or a `Percorso` point
  (`BuildRoutePointGcjLeaf`, a leaf added under the route only for points
  currently in China) whenever `GcjTransform.IsInChina(lat, lon)` is true.
  Clicking applies `Gcj02ToWgs84` (C→W) or `Wgs84ToGcj02ForExport` (W→C)
  immediately (map + nav tree refresh), through `PushUndo` like any other
  coordinate edit, with a status-bar confirmation
  (`ApplyGcjToPoi`/`ApplyGcjToRoutePoint`).

- **Export can combine POI groups and routes into a single file**
  (`MainWindow.OnExportAll`, toolbar icon right after "Importa", mirrors
  `OnImportKmzUnified` reading a mixed KML in one pass). For KML/KMZ,
  `BuildCombinedKmlDocument` merges the `<Style>`/`<Folder>` fragments from
  `PoiService.BuildKmlDocument`/`PercorsoService.BuildKmlDocument` (both
  `internal`, not `private`, specifically for this reuse) under one
  `<Document>` — `RenameKmlStyleIds` prefixes every `<Style id="...">` and
  matching `<styleUrl>` with `poi_`/`route_` first, because `PoiGroup.Id`
  and `Percorso.Id` are independent per-project sequences that both start
  at 1 and would otherwise collide once merged (verified with a standalone
  reflection-based smoke test before shipping). For GPX, waypoints and
  tracks just go in the same `<gpx>` root (the format supports both
  natively, no id collision possible). `BootstrapIcons.Import`/`Export` are
  the Bootstrap Icons `download`/`upload` glyphs (tray + arrow; chosen
  after showing the user several alternatives — box-arrow, file-arrow,
  cloud-arrow, arrow-in-square — rendered side by side with `cairosvg`),
  used for both the toolbar actions and the "Esporta"/"Importa" tree
  buttons (previously the generic `Save` icon). Each constant's path `d`
  concatenates the two official `<path>` subpaths (tray + arrow) of the
  source SVG into one string, verified by rendering before committing.

- **CSV is a fourth import/export format, alongside KMZ/KML/GPX** —
  `Services/CsvIo.cs` is a small hand-rolled RFC 4180 reader/writer (comma
  separator, `"..."` quoting for fields containing a comma/quote/newline,
  doubled `""` for a literal quote inside a quoted field; no NuGet
  dependency, same reasoning as the XML-based formats already using only
  the .NET SDK). Two separate flat, tabular CSVs, not one combined/nested
  file like KML — chosen so each opens cleanly in Excel/LibreOffice with
  no column meaningless for the other type:
  - **POI** (`PoiService.ExportCsvAsync`/`ImportCsv`): one row per POI —
    `Gruppo,Icona,Colore,Nome,Lat,Lon,Descrizione`. Rows sharing the same
    `Gruppo` become one `PoiGroup`, in first-appearance order;
    `Icona`/`Colore` are read from that group's *first* row only.
  - **Routes** (`PercorsoService.ExportCsvAsync`/`ImportCsv`): one row per
    *point* — `Percorso,Colore,Descrizione,IndicePunto,Lat,Lon`. Rows
    sharing the same `Percorso` become one `Percorso`, points reordered by
    `IndicePunto` (not file row order) so a hand-reordered/hand-edited CSV
    still comes back correct; a route left with fewer than 2 points after
    parsing is dropped (not drawable).

  Always WGS84 in both directions, no GCJ-02 prompt (`MainWindow.
  ImportFromFileAsync`/`OnExportPoiGroups`/`OnExportPercorsi` treat `.csv`
  like KML/KMZ, not like GPX) — CSV is a format native to this app, not one
  realistically produced by a Chinese mapping app, unlike GPX.

  Import auto-detects which of the two a given `.csv` is
  (`MainWindow.DetectCsvKind`, header-based: `IndicePunto` present → route
  CSV, else `Nome`+`Lat`+`Lon` present → POI CSV, else rejected with an
  explicit error) since — unlike the KML/GPX unified import, where
  `PoiService`/`PercorsoService` both harmlessly ignore the placemark
  shapes they don't understand in the *same* file — the two CSV shapes
  can't both be tried against one file blindly (a route CSV's columns
  would partially satisfy the POI parser's minimum requirements in
  degenerate cases, so the header check happens first and only one
  service's `ImportCsv` runs).

- **OSM tag values in an unfamiliar script are ASCII-only, never left
  garbled.** `Services/AsciiText.cs` centralizes this (used by both the
  live Overpass search in `PoiSearchService.PickBestName`/
  `BuildOsmTagsString` and by `PoiService`/`PercorsoService`'s KML/GPX
  import, where extra tags often arrive as free-text lines inside
  `<description>` rather than real XML elements). Name resolution tries
  `name:it`/`name:en` (whichever matches the current UI language first,
  `AsciiText.NamePriorityKeys`) then `int_name` then the raw `name`,
  returning the first candidate that's already ASCII; if none are, it
  strips non-ASCII characters from the best candidate found rather than
  falling back to garbled/口-square text. Other tag values (in
  `BuildOsmTagsString`/`SanitizeMultilineAscii`) get the same per-line
  treatment, and a `key=value` line whose value goes empty after stripping
  is dropped entirely instead of showing a dangling `key=`.
  `AsciiText.StripNonAscii` first runs a **Unicode NFKD normalization**
  before filtering out characters `> 127`: an accented Latin letter (é, í,
  ü, ç...) decomposes into its base letter plus a separate combining mark,
  and only the mark (itself `> 127`) gets dropped — so "Pekín"/"Südbahnhof"
  clean up to "Pekin"/"Sudbahnhof", not the earlier "Pekn"/"Sdbahnhof"
  (removing the whole accented codepoint mutilated the word instead of
  just de-accenting it). For non-Latin scripts (Chinese, Cyrillic...) NFKD
  doesn't decompose into ASCII components, so the behavior there is
  unchanged (full removal). Found and fixed via a live Overpass query
  against real Beijing station data (`name:es=Pekín`, `name:de=Peking
  Südbahnhof`) before shipping. `BuildOsmTagsString` also now (a) **drops
  the entire tag if the *key itself* is non-ASCII** (e.g. real OSM data
  like `railway:position:exact:京沪`, a line-name suffix in Chinese) rather
  than showing a mutilated or duplicate-looking key — a key has no
  sensible ASCII fallback the way a name/value does; (b) joins tags with
  **newline, not `;`**, and collapses repeated `;` left over after
  stripping a non-ASCII segment out of a multi-value field (e.g.
  `alt_name=Beijing South;北京南站;...` → `alt_name=Beijing
  South;Beijing South Railway Station`, not a dangling `;;` or a value
  broken across lines) — `;` is a legitimate *internal* separator in some
  OSM values, so using it as the separator *between* tags too would (and
  did) split those values in half wherever they got re-split by consumers
  (`MainWindow`'s tooltip and `ConfirmPoiSearchResult`, and
  `StripNoiseTagsForAi` in `PoiSearchService`, all updated to split on `\n`
  instead).

- **File pickers (open/save project, import, export, PDF) start in the
  last folder actually used**, not the OS/portal's own "Recent" default.
  `AppPreferencesService.LoadLastUsedFolder`/`SaveLastUsedFolder` persist a
  single global path; `MainWindow.GetSuggestedStartFolderAsync`/
  `RememberLastUsedFolder` wire it into every `FilePickerOpenOptions`/
  `FilePickerSaveOptions.SuggestedStartLocation` and update it after every
  successful pick. Falls back silently to the OS default if the saved
  folder no longer exists (`TryGetFolderFromPathAsync` returning `null`,
  e.g. an unmounted external drive).

- **Fallback POI group naming uses the file name.** When a KML has no
  `<Folder><name>` (or the Placemark/`<wpt>` isn't inside any Folder), the
  imported group is named after the source file (`Path.GetFileNameWithoutExtension`,
  threaded through as `fileNameHint` into `PoiService.ImportKmz`) instead of
  a generic "Importati"/"Gruppo N" — only when the file itself doesn't
  provide a real name. Routes without a `<name>` still fall back to
  "Percorso N" (not file-based) — this wasn't part of the same request and
  is inconsistent on purpose until someone asks for it too.

- **`KmlIo.SanitizeName` strips path-like `<name>` values down to their last
  segment.** Seen in practice: a GPS/photo-tracking export that names every
  track `<name>` after its source album folder, e.g.
  `"/mnt/nas/.../2026.03.11"` — quotes and all, as literal text. Applied via
  `PoiService.ResolveName`/`PercorsoService.ResolveLabel` (fallback-aware:
  used for Folder/group names and route labels, where empty-after-sanitizing
  still falls back to the generic name) and directly for POI item/GPX `<wpt>`
  labels (no fallback needed there — empty label is fine). NOT applied to
  `<description>` fields — a path there is plausibly real free-text content,
  not a mislabeled name.

- **`ReadPickedFileBytesAsync` (in `UI/MainWindow`) reads picked files
  defensively.** It tries the Avalonia `IStorageFile` stream first, falls
  back to `TryGetLocalPath()` + `File.ReadAllBytesAsync`, and retries a
  couple of times with a short delay — some Linux file-picker backends
  (xdg-desktop-portal document mounts, network shares) can transiently
  report/return an empty file right after selection. If every attempt still
  comes back empty, it throws with diagnostic detail (name, resolved local
  path, stream length, FileInfo length) rather than silently failing —
  useful to distinguish "the source file is genuinely 0 bytes" (seen in
  practice: a corrupted GPS export) from an actual read-timing bug.

- **Nav tree icon ordering is a fixed convention**: wherever a branch/item
  shows more than one action icon, they always appear in this order (only
  the applicable ones are shown) — importa, esporta, aggiungi, modifica,
  cancella, nascondi (👁), blocca (🔒/🔓). Keep new action icons consistent
  with this order when touching `BuildNavigationTree`/`BuildPoiGroupNavHeader`/
  `BuildPercorsoNavItem`/`BuildPageListItem` etc. in `UI/MainWindow`.

- **Moving a POI to another group is a cut/paste gesture, not a dialog
  picker.** Each `PoiItem` leaf (`BuildPoiItemLeaf`) has an always-visible
  ✂ ("Cut") icon — clicking it toggles that POI into `_multiSelectedPoiKeys`
  (a `HashSet<(GroupId, ItemId)>`, still also toggleable via Ctrl+click on
  the row as a legacy shortcut). As soon as that set is non-empty,
  `BuildPoiGroupNavHeader` replaces the *entire* action-icon row of every
  OTHER group (not the source group(s) of the cut items, which keeps its
  normal icons so more/fewer POI can still be cut from it) with a single
  📋 ("Paste") icon and a light-green header background; clicking it calls
  `PasteSelectedPoiIntoGroup(target)` directly — no group-picker dialog,
  the target is whichever group's paste icon was clicked. Escape (in
  `OnMainWindowKeyDown`, independent of the various `_addXMode` checks)
  clears the selection and cancels the whole operation. Replaced an earlier
  design (Ctrl+click only, plus a 🔀 shuffle icon opening a `ComboBox`
  picker dialog) that the user found unintuitive — the previous
  `ShowGroupPickerDialogAsync`/`MoveSelectedPoiToGroupAsync` were removed
  outright, not kept as a fallback.

- **Locking (`IsLocked`) prevents accidental map-drag moves, and — unlike
  visibility — is persisted in the project file.** `MapPage`, `PoiGroup`, and
  `Percorso` each carry an `IsLocked` bool (default false). Toggled via the
  🔒/🔓 icon in the nav tree (per-page in `BuildPageListItem`, per-group in
  `BuildPoiGroupNavHeader`, per-route in `BuildPercorsoNavItem`). Enforced at
  the hit-test stage in `MainWindow`: a locked page is skipped by the
  page-drag branch in `OnMapPointerPressed` (falls through to map pan
  instead), and locked groups/routes are skipped entirely by
  `FindPoiAtPoint`/`FindRoutePointAtPoint` so their POI/vertices can't be
  picked up for dragging. Locking does *not* block edit/delete via their
  explicit nav-tree buttons — only accidental drag.

- **Three things auto-lock, on top of the manual 🔒 toggle:**
  1. Anything brought in via `OnImportKmzUnified` (KMZ/KML/GPX import) is
     `IsLocked = true` immediately — imported data is treated as "finalized,
     don't nudge it" until the user explicitly unlocks it.
  2. `OnOpenProject` force-locks every page/group/route right after
     `_projSvc.LoadAsync` — reopening a `.stradario` file assumes you're
     mostly there to view/print it, not rearrange it; saved `IsLocked`
     values from a previous session are overwritten to `true` on load (not
     preserved/toggled), by design.
  3. **Idle auto-lock**: an unlocked page/group/route with no interaction for
     `StradarioSettings.AutoLockSeconds` (default 60, editable in
     `SettingsWindow`, `0` disables it) gets locked automatically. Tracked via
     three session-only `Dictionary<int, DateTime>` last-touch maps in
     `MainWindow` (`_pageLastTouchUtc`/`_poiGroupLastTouchUtc`/
     `_percorsoLastTouchUtc`, cleared on new/open project) updated by
     `TouchPage`/`TouchPoiGroup`/`TouchPercorso` at every create/edit/drag-end/
     manual-unlock call site, and checked every 5s by a `DispatcherTimer`
     (`_autoLockTimer`, started in the constructor,
     `OnAutoLockTimerTick`). An item not yet in its map is treated as
     "touched now" the first time the timer sees it, so pre-existing
     never-touched-this-session items don't insta-lock.

- **Existing routes can be extended graphically, not just drawn from
  scratch.** The route's "➕" nav-tree icon (`StartAddRoutePointsMode`) enters
  `_addRoutePointsMode`: clicks append/prepend points directly to the live
  `Percorso.Points` list (no scratch/preview object — the normal route
  render already reflects it live). Which end gets extended is decided once,
  from the first click of the session, by proximity to the route's current
  first vs. last point (`_addRoutePointsPrepend`); shift+click or Enter
  (`FinishAddRoutePoints`) ends the session, right-click undoes the last
  point *added this session* (falls through to canceling the mode once the
  session-added count reaches zero, never eating pre-existing points),
  Escape cancels outright — same interaction language as `_addRouteMode`'s
  from-scratch drawing.

- **Export offers KMZ/KML/GPX, chosen by the extension picked/typed in the
  save dialog** (`OnExportKmz`/`OnExportPercorsiKmz` in `UI/MainWindow`
  switch on `Path.GetExtension`). `PoiService`/`PercorsoService` each expose
  `ExportKmzAsync` (zipped, POI icons embedded as PNG), `ExportKmlAsync`
  (same KML document written raw, no zip — POI style falls back to
  color-only `IconStyle` since there's no container for the PNGs), and
  `ExportGpxAsync` (`<wpt>` per POI, `<trk>` per route; GPX has no
  folder/group concept so POI grouping is flattened, and no standard color
  field so route colors aren't preserved in GPX).

- Per-item/per-group **visibility toggles** (the 👁 icons in the nav tree) are
  session-only UI state (`_hiddenPoiGroupIds`, `_hiddenPercorsoIds`,
  `_poiVisible`, `_percorsiVisible`, `_pagesVisible` in `MainWindow`) — not
  persisted to the project file (contrast with `IsLocked` above, which is).
  They filter what's passed to
  `MapRenderer.RenderMap` on the interactive map only; PDF export always
  renders everything regardless of these toggles. `OnExportAll` ("Esporta
  tutto") is the one exception: it exports only the currently visible POI
  groups/routes (filtered the same way as the map), not the whole project —
  explicit user request, "quello che vedo ora" rather than everything ever
  created; the per-group/per-route single-item export icons and the
  "esporta tutti i gruppi POI"/"esporta tutti i percorsi" branch actions
  still export unconditionally, unaffected by visibility.

- **A hidden POI group/route is treated as fully "untouchable", not just
  invisible on the map.** `BuildPoiGroupNavHeader`/`BuildPercorsoNavItem`
  compute an *effective* `visible` that combines the per-item hidden set
  AND the global toggle (`!_hiddenPoiGroupIds.Contains(group.Id) &&
  _poiVisible`, same pattern for routes/`_percorsiVisible`) — when false:
  the group/route is forced permanently collapsed (its `expanded` var is
  `visible && ...`, and the header's own `PointerPressed` toggle handler
  early-returns without ever expanding it, even while a nav-tree text
  filter would otherwise force every match open) so its POI/route-point
  leaves never render at all; every action icon except the 👁 itself is
  passed `enabled: visible` to `DialogUi.MakeTreeIconButton`'s new
  `enabled` parameter (`IsEnabled = false` + reduced `Opacity` on the glyph
  + a "no-entry" cursor, since the button's own disabled pseudostate isn't
  visually obvious without a fuller theme) — add/edit/delete/lock/export
  and, for POI groups, the cut→paste "incolla" target role are all blocked.
  The 👁 button itself stays enabled and reads only `_hiddenPoiGroupIds`/
  `_hiddenPercorsoIds` directly (not the combined `visible`), so it's
  always the one way back to re-showing the group even while hidden.
  Rationale (explicit user request): "se non lo vedi non lo puoi
  toccare" — this was already true for *map* interaction (`FindPoiAtPoint`/
  `FindRoutePointAtPoint` already skip hidden groups/routes at hit-test
  time, so dragging was never possible), this extends the same guarantee
  to the nav-tree UI itself, which previously let you freely edit/delete/
  add-to a group you'd hidden.

- **`FontResolver`** implements `IFontResolver` because PdfSharpCore can't find
  system fonts on Linux; it scans standard font dirs on both OSes. Must be
  registered before any `XFont` is created.

- **Tile servers** are a fixed list in `TileServers.All` (`Models`), selectable
  in Settings; the chosen URL template (`{z}/{x}/{y}`) is stored per-project.

- **PDF map contrast (`StradarioSettings.PdfContrastMode`)** — opt-in,
  PDF-export-only (never applied to the interactive on-screen map), selectable
  in `SettingsWindow` as "Nessuno" / "Contrasta colore" / "Contrasta B/N" /
  "Enfatizza strade".
  Applied by `Services/MapContrastFilter.cs` as an `SKColorFilter` on the
  composited tile bitmap in `PdfGenerator.RenderMapPageAsync`/
  `RenderOverviewAsync`, *before* routes/POI are drawn on top, so vector
  overlays stay crisp. Motivation: OSM Carto's standard style differentiates
  polygons (buildings, landuse, park, primary roads...) mostly by *hue* at
  nearly identical *lightness* (pastel fills cluster around L≈0.70–0.96,
  confirmed by sampling a real urban tile) — a naive grayscale conversion
  collapses them all into the same light grey, unreadable on a B/N printer.
  "Contrasta colore" boosts saturation then applies a linear contrast matrix
  (stays in color). "Contrasta B/N" converts to grayscale by perceptual
  luminance then reshapes it through a sigmoid ("S-curve") LUT
  (`SKColorFilter.CreateTable`) tuned with `pivot=0.78, steepness=6.0` —
  centered in the middle of that 0.70–0.96 pastel band so it's the *fills
  themselves* that get pulled apart from each other, not just separated from
  the already-dark casings/text. A steeper/higher pivot (tried at 0.85/9.0)
  looked correct on paper but actually made buildings collapse toward the
  same dark grey as roads, because it put a narrow cliff *inside* the
  building↔background gap instead of spreading the whole cluster — verified
  by rendering a real Rome-center OSM tile through both curves and comparing
  pixel histograms/luma before trusting the tuning. **Skia's `SKColorMatrix`
  operates on 0..1-normalized components (bias included), not 0..255 like
  Android's `ColorMatrix`** — an initial `t = 128*(1-contrast)` bias
  (0..255-scale thinking) blew every pixel to solid black; the fix is
  `t = 0.5*(1-contrast)`. In "Contrasta B/N" mode, `DrawRoutesOnBitmap`/
  `DrawPoisOnBitmap` (and the overview page's vector route lines) also force
  routes/POI to solid black instead of their stored color — on a desaturated
  map the group colors are no longer distinguishable from each other or from
  the basemap, so black-on-white (they already draw a white halo/shadow
  behind lines and text) is more legible than a mid-grey.

- **`PdfContrastMode.RoadEmphasis`** ("Enfatizza strade") is not a linear
  `SKColorFilter` — it needs a per-pixel HSL decision, so `MapContrastFilter.
  ApplyRoadEmphasis` walks `SKBitmap.Pixels` directly (bulk buffer copy, far
  faster than per-pixel `GetPixel`/`SetPixel`). Classification: pixels with
  saturation < `AchromaticSatMax` (15) are treated as road casings/borders/text
  and left untouched; warm-hued (orange/red/yellow) pixels above
  `RoadMinSaturation` (50) are treated as road fill and saturated+darkened;
  everything else (area fills — buildings, landuse, water, parks) is pushed
  toward white. **Do not add a lightness cutoff to the "achromatic" branch**
  — an earlier version also required lightness < 55 to count as linework,
  which wiped out minor/residential road casings: sampling a real OSM tile
  (zoom 16, Rome) showed genuine casing grays at many lightness levels (29%,
  45%, 60%, 73%, 80%...), while *every* real area fill sampled had
  saturation ≥15% (residential fill ≈17%, park ≈86%, etc.) — so saturation
  alone already separates roads/borders from fills; gating on lightness too
  only ever discards legitimate light-gray road casings. Verified by
  rendering the filter over a downloaded tile before/after the fix.

- **`PdfContrastMode.AdaptiveContrast`** ("Contrasto adattivo (locale)") is
  CLAHE (Contrast-Limited Adaptive Histogram Equalization) instead of
  `BlackWhite`'s single global S-curve: it computes a separate tone-mapping
  CDF per tile of an 8×8 grid (`ClaheGridSize`) and bilinearly interpolates
  between the 4 nearest tiles' CDFs per pixel — so an area whose brightness
  distribution differs a lot from the "average" tile the global curve was
  tuned on (a large near-uniform park, a coastline dominated by water) still
  gets appropriately stretched contrast, and stays in COLOR (unlike
  `BlackWhite`). Two things changed from a naive first implementation after
  rendering the result on real downloaded tiles (zoom-16 Colosseo/Rome, and
  a tile with a large near-uniform green area chosen specifically to stress
  the failure mode below):
  1. **Operates on perceptual luma (Rec.709), not HSL lightness**, scaling
     each pixel's R/G/B by `newLuma/oldLuma` (like a local exposure
     correction) instead of reassembling via `SKColor.FromHsl(h, s, newL)`.
     An HSL-based version produced visibly more saturated/orange roads and
     buildings — L isn't perceptually decoupled from the rest of an HSL
     color the way luma is from RGB ratios, so remapping it and
     reassembling via the same H/S distorted color appearance.
  2. **Clip limit tuned to 2.0×** the average per-bin histogram height
     (`ClaheClipLimit`): a more permissive 3.0× produced a visible banding
     artifact right at the tile grid lines specifically over the large
     near-uniform green area — a nearly-flat tile's histogram has almost
     all its mass in 2-3 bins, and even after clipping that spike still
     dominates the CDF, amplifying tiny real differences between adjacent
     tiles into a visible seam despite the bilinear blend.

- **`MapContrastFilter.ApplyEdgeReinforcement`** ("Rinforza contorni") is an
  independent toggle (`StradarioSettings.PdfEdgeReinforcement`), not a
  `PdfContrastMode` value — it layers on top of whichever mode is selected
  (including `None`), via `PdfGenerator.ApplyContrastPipeline` (shared by
  both the per-page map render and the overview render) applying it right
  after the mode's own transform. Sobel 3×3 on perceptual luma → gradient
  magnitude → 3×3 max-filter dilation (thickens detected edges by ~1-2px,
  addressing the motivating problem: OSM Carto's 1px strokes become
  capillary-thin hairlines at high print DPI) → normalize/threshold →
  darken the original pixel proportionally (never lightens, unlike a
  symmetric unsharp mask, so it never washes out already-light fills
  further). `EdgeThresholdLow`/`High` (0.35/0.7) and `EdgeDarkenFactor`
  (0.5) were tuned by rendering on the same two real tiles as
  `AdaptiveContrast` above: an initial attempt (0.08/0.35 threshold, 0.85
  darken) blackened almost every road and label into illegibility — the
  3×3 dilation already expands the "edge" area a lot on its own, so it
  needs a high threshold (only the strongest gradients count) and a
  moderate darken factor, not both aggressive at once.

- **`MapContrastFilter.ApplyFloydSteinbergDither`** ("Retinatura per stampa
  B/N") is likewise an independent toggle
  (`StradarioSettings.PdfDitherBlackWhite`), but unlike edge reinforcement
  it only has an effect when `PdfContrastMode == BlackWhite`
  (`SettingsWindow`'s corresponding checkbox is disabled otherwise, and
  `PdfGenerator.ApplyContrastPipeline` gates the call on the same
  condition) — classic error-diffusion dithering (7/16 right, 3/16
  bottom-left, 5/16 bottom, 1/16 bottom-right) only makes sense as a
  refinement of the grayscale output, not of a still-colored mode.
  Motivation: on an actual monochrome laser printer, `BlackWhite`'s
  continuous grayscale gets re-dithered unpredictably by the printer's own
  driver; an app-controlled dither pattern preserves fills (parks, water)
  as a recognizable dot texture instead of a flat gray block the driver
  might collapse differently. Must run on the bitmap **after**
  `BuildBlackWhiteContrast`'s S-curve, never on raw tile luma — verified by
  rendering both orders: dithering raw luma (almost all near-white, OSM
  Carto pastels) produces only noise, while dithering the already-stretched
  S-curve output preserves the fill/background separation the curve
  achieved. Also must run **after** `ApplyEdgeReinforcement`, never before
  — verified the same way: darkening edges on the still-continuous
  grayscale gives solid, clean road outlines; dithering first and then
  darkening breaks the outline up into the dither pattern instead.

- **App icon**: `Resources/AppIcon/` holds a hand-drawn (SkiaSharp, not a
  downloaded asset) road+pin glyph at several sizes plus a multi-resolution
  `StradarioApp.ico`. `icon-256.png` is embedded as a resource
  (`<EmbeddedResource LogicalName="StradarioApp.AppIcon.png">` in the
  `.csproj`) and loaded via `Assembly.GetManifestResourceStream` — both by
  `Program.cs` (`App.LoadAppIcon`, sets `Window.Icon` so it works identically
  in `dotnet run` and single-file publishes, where there's no `Resources/`
  folder next to the executable) and by `UI/AboutWindow` (shown inline in the
  dialog). `StradarioApp.ico` is wired via `<ApplicationIcon>` for the
  Windows `.exe`'s own icon (Explorer/taskbar); harmlessly ignored by the
  Linux build. The road curve and the pin are deliberately kept as two
  separate, non-overlapping shapes — an earlier version let the pin's
  teardrop tip overlap the road stroke, which read as a keyhole/blob at
  16-32 px instead of "road + pin".

- **`<Version>` in `StradarioApp.csproj`** is the single source of truth for
  the running app's version (read via `Assembly.GetName().Version` in
  `Services/UpdateChecker.CurrentVersion`, shown in `UI/AboutWindow`) — bump
  it by hand for every release, matching the git tag (`v1.0.5` ↔
  `<Version>1.0.5</Version>`), *before* tagging/publishing, or the update
  check compares against a stale number.

- **`Services/UpdateChecker`** checks `GET
  api.github.com/repos/paolobia/StradarioApp/releases/latest` (no auth
  needed, same `StradarioApp/1.0 (educational use)` User-Agent convention as
  the rest of the app) and compares `tag_name` (stripped of its `v` prefix)
  against `CurrentVersion`. Any failure (offline, GitHub rate limit,
  unexpected JSON) swallows to `null` — "no update" — never an exception:
  it's a best-effort background check, not a required feature.
  `MainWindow`'s constructor fires it once at startup
  (`CheckForUpdateOnStartupAsync`) and, only if a strictly newer version
  exists, shows a persistent (not auto-dismissing, unlike
  `ShowStatusMessage`) orange notice in a 4th status-bar column — clicking it
  opens the release's GitHub page. `UI/AboutWindow` reuses the same checker
  for a manual "Controlla aggiornamenti" button.

- **`UI/AboutWindow` uses `SizeToContent.Height`, not a fixed `Height`.** An
  earlier version hard-coded `Height = 420`, sized for the dialog's resting
  state; once "Controlla aggiornamenti" grew the status text by a line
  and/or revealed the "Apri pagina della release" button, the extra content
  pushed the "Chiudi" button below the fixed window bottom, clipping it.
  Also gives the root `StackPanel` an explicit `Width` (rather than
  Auto-sizing to whichever child happens to be widest) so every child
  centers against the same reference frame regardless of which text is
  current — and gives the dynamically-updated status `TextBlock` that same
  explicit `Width` too: left as Auto, its `DesiredSize` was measured once
  while the text was still empty, and updating `.Text` afterwards (from the
  async update check) rendered truncated instead of re-wrapping/centering
  at full width.

- **POI search target group is whichever group the user has left expanded
  in the nav tree**, not an implicit "first unlocked group" guess.
  `MainWindow.ResolvePoiSearchTargetGroup` (used only by
  `ConfirmPoiSearchResult`, at the moment a search result is actually
  clicked/confirmed) looks at `_navCollapsedGroupIds`: exactly one expanded
  group → that's the target; zero expanded → falls back to the previous
  behavior (first non-`IsLocked` group, else the first group, else create
  one on the fly); **more than one expanded group is a hard error** (status
  bar, `MainWindow_PiuGruppiPoiAperti`) rather than silently picking one —
  ambiguous intent shouldn't guess which group the user meant.

- **Imported POI groups (KMZ/KML/GPX) get distinct colors from each other
  and from groups already in the project.** `PoiService.ImportKmz` has no
  color information to read from the source file, so every imported group
  used to come back with the same `PoiIconRenderer.DefaultColorHex` —
  indistinguishable on the map from any other group already using that
  default. `MainWindow.AssignDistinctColors` (called from
  `ImportFromFileAsync` right after import, before the groups are added to
  `_project.PoiGroups`) assigns each newly imported group the first unused
  color from `PoiIconRenderer.Palette`, tracking colors already claimed
  both by pre-existing groups and by other groups imported in the same
  file; recycles from the start of the palette once it's exhausted.

- **A route created via OSRM instradamento (`OnCreatePercorsoInstradato`)
  has its point list simplified before being saved**, not stored raw as
  returned by OSRM. `MainWindow.SimplifyCollinearPoints` repeatedly drops
  any point whose perpendicular distance from the line through its two
  current neighbors is below `CollinearToleranceMeters` (1 m) — OSRM's full
  geometry packs many near-collinear vertices along straight stretches that
  add no real geometric information. Runs to a fixed point (removing a
  point can make its former neighbors newly collinear with each other), not
  a single pass.

- **`Services/RouteInstradationService`'s OSRM calls have a THREE-tier TLS
  fallback**, added incrementally from real beta-test failures, each one
  diagnosed on an actual user machine rather than guessed: 1) default
  `HttpClient` with `EnabledSslProtocols = Tls12 | Tls13`; 2) if that fails
  with an SSL-related exception (`IsSslRelated`, walks `InnerException`
  looking for `AuthenticationException`/`Win32Exception`), retry with a
  second `HttpClient` forcing `Tls12` only (some Windows installs have an
  unstable TLS 1.3 SChannel implementation); 3) if *that* also fails with
  an SSL-related exception, retry with `Services/BouncyCastleHttpClient.cs`
  — a hand-rolled HTTPS GET client using BouncyCastle (fully managed TLS,
  no native/OS dependency) instead of `HttpClient`/SChannel entirely. Tier
  3 exists because tier 2 alone wasn't sufficient for one real case: a
  user's Windows machine had NO cipher suite in common with the server at
  all (confirmed via IIS Crypto — the OS's SChannel only listed CBC
  ciphers, no GCM/AEAD entries whatsoever), which no `EnabledSslProtocols`
  combination can fix since the problem isn't protocol version, it's total
  absence of modern cipher suite support in the OS's TLS library. Diagnosed
  step by step (not guessed) before concluding this: antivirus/firewall
  ruled out, browser reached the server fine (proves DNS/network are fine,
  but browsers use their own TLS stack, not SChannel — doesn't prove .NET
  works), `Invoke-WebRequest` in PowerShell on the *same* machine failed
  identically (PowerShell shares .NET/SChannel with the app, isolating the
  problem to SChannel itself, not app code or network).
  `BouncyCastleHttpClient.GetStringAsync` validates the server's
  certificate itself via `System.Security.Cryptography.X509Certificates.
  X509Chain` against the OS certificate store (same trust anchors a
  browser uses) plus manual hostname matching against the certificate's
  Subject Alternative Names — BouncyCastle only does the cryptographic
  handshake, it doesn't decide whether to trust the server, so this step
  is required to keep the same security guarantee as a normal HTTPS
  request. **The SAN format from `X509Extension.Format(false)` is NOT
  consistent across platforms** — `"DNS Name=value"` on Windows,
  `"DNS:value"` on Linux (OpenSSL-backed .NET) — a first version that only
  recognized the Windows format silently extracted zero names on Linux,
  which made even `router.project-osrm.org`'s own legitimate certificate
  fail hostname validation; caught by testing end-to-end against the real
  server (plus `badssl.com`'s expired/self-signed/wrong-host test
  endpoints, verified they're correctly *rejected*) before trusting it.

- **Modalità batch da riga di comando** (`Services/BatchRunner`, agganciata
  all'inizio di `Program.Main` dopo `FontResolver.Register()`): se gli
  argomenti contengono `--pdf`/`--kml`/`--csv`/`--help`, niente Avalonia —
  carica il `.stradario` posizionale, applica le chiavi API globali (come
  `ApplyGlobalPreferences`) ed esporta. `--kml` è ripetibile e sceglie il
  formato dall'estensione (`.kmz`/`.kml`/`.gpx`, POI+percorsi combinati via
  `Services/CombinedExportService`, estratto da `MainWindow.OnExportAll` per
  essere condiviso); `--csv x.csv` scrive `x_poi.csv` e `x_percorsi.csv`.
  Nessun override delle impostazioni da CLI, esporta sempre tutto (i toggle
  di visibilità sono stato di sessione), mai correzione GCJ-02. Uscita 0 ok /
  1 errore / 2 uso errato. `Main` ora ritorna `int`; su Windows (exe
  `WinExe`) `AttachConsole(-1)` aggancia la console del padre per l'output
  — **non verificato su Windows**, provato solo su Linux.

- **Apertura file da riga di comando / associazione `.stradario`**:
  `Program.App.OnFrameworkInitializationCompleted` cerca tra `desktop.Args`
  il primo argomento non-opzione che termina in `.stradario` ed esiste, e
  all'evento `Opened` della finestra chiama `MainWindow.OpenProjectOnStartup`
  (wrapper pubblico di `OpenProjectFromPath`). Non interferisce con la
  modalità batch (scatta solo con `--pdf`/`--kml`/`--csv`/`--help`).
  L'associazione col SO è manuale (`StradarioApp %f` / `StradarioApp.exe "%1"`);
  ogni doppio clic avvia una nuova istanza (nessuna istanza unica).

## Interaction model (MainWindow)

Left click = recenter view; right click = add a page centered on the clicked
point; drag = pan; scroll = zoom; a selected page can be dragged to move it.
Auto-labels (A1, B2…) come from `ProjectService.GenerateAutoLabel`, derived from
each page center's spatial rank in lat (rows) and lon (columns). Existing POI
markers and route vertices can be dragged directly, without prior selection
(checked before the page-drag/pan hit-test in `OnMapPointerPressed`).

Adding a page (`_addPageMode`), drawing a route (`_addRouteMode`), and adding
a POI (`_addPoiMode`) are mutually exclusive: starting one cancels any other
in progress (`CancelAllAddModes` in `MainWindow`). While drawing a route,
left-click and shift+click are repurposed as described above under
"Percorsi"; while in add-POI mode, left-click places the new POI and
right-click/Escape cancels — page add/drag, POI/vertex drag, and map pan all
work normally once no add-mode is active.

While drawing/extending a route (`_addRouteMode`/`_addRoutePointsMode`), a
left-button press does **not** add a point immediately — it starts the same
generic drag state as a plain map pan (`_isDragging`/`_dragStart` in
`OnMapPointerPressed`), so `OnMapPointerMoved`'s existing pan branch runs
unconditionally and the view scrolls in real time. Only in
`OnMapPointerReleased`, if the pointer moved less than
`ClickVsPanThresholdPx` (4px) since the press, is it treated as a click and
`AddPointToDrawingRoute`/`AddPointToExtendedRoute` actually appends the
point — otherwise it was a pan and nothing is added. Before this, every
press-drag-release performed while trying to pan the view mid-drawing
appended a stray point at the release location, a real usability complaint.

**Scroll-wheel zoom keeps the geo point under the cursor fixed on screen**
(`OnMapWheelChanged`), not the view center — the standard behavior of every
interactive map (Google Maps, OSM...). It reads the cursor's geo coordinate
*before* changing `_viewZoom`, then re-solves `_viewCenterLon`/`_viewCenterLat`
so that same coordinate projects back to the same pixel afterward (inverting
`GeoUtils.GeoToPixel`'s tile-unit math by hand, since there's no ready-made
inverse helper for "given target pixel and zoom, find the center").
