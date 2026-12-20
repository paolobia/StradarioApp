// =============================================================================
// Services/PdfGenerator.cs
//
// SINOSSI: Generazione del PDF dello stradario usando PdfSharpCore e SkiaSharp.
//   - Le pagine vengono ordinate da sinistra a destra, dall'alto al basso
//   - Ogni pagina PDF contiene: la mappa del quadrante, il numero di pagina,
//     e i riferimenti alle pagine adiacenti (N, S, E, O) nei bordi
//   - La prima pagina è un indice con griglia delle pagine
//   - Scarica i tile OSM per ciascuna pagina al DPI e scala specificati
// =============================================================================

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using SkiaSharp;
using StradarioApp.Models;

namespace StradarioApp.Services
{
    public class PdfGenerator
    {
        private readonly HttpClient _http;
        private const string UserAgent = "StradarioApp/1.0 (educational use)";

        // Margine per i bordi con indicazioni adiacenti (mm): definito in
        // StradarioSettings.BorderMarginMm, non qui, perché anche
        // GetPageWidthKm/GetPageHeightKm (quindi GeoUtils.CalcPageBounds) ne
        // hanno bisogno per calcolare GeoBounds sulla stessa area che viene
        // davvero stampata — vedi il commento lì per il bug reale che questo
        // ha causato quando le due costanti erano disallineate.
        private const double BorderMarginMm = StradarioSettings.BorderMarginMm;

        public PdfGenerator()
        {
            _http = new HttpClient();
            _http.DefaultRequestHeaders.Add("User-Agent", UserAgent);
        }

        // Genera il PDF dello stradario sul path specificato.
        // progress: callback con (paginaCorrente, totalePageine, messaggio)
        public async Task GenerateAsync(
            StradarioProject project,
            string outputPath,
            Action<int, int, string>? progress = null,
            string? coverTitle = null)
        {
            var settings = project.Settings;
            var pages    = project.Pages;

            // Nessun blocco su "0 pagine": un progetto può avere solo
            // POI/percorsi senza ancora alcuna pagina mappa definita, e il
            // PDF deve comunque generarsi (copertina, eventuali elenchi
            // POI/percorsi, indice, mappa riassuntiva) — richiesta esplicita
            // dell'utente. La mappa riassuntiva ricava comunque i suoi
            // confini da POI/percorsi quando non ci sono pagine (v.
            // CalcOverallBounds), quindi resta utile anche in quel caso.

            // Ordina le pagine da sinistra a destra, dall'alto al basso,
            // rispettando gli allineamenti orizzontali con tolleranza.
            // Algoritmo:
            //   1. Raggruppa le pagine in "righe" orizzontali: due pagine sono
            //      nella stessa riga se i loro centri di latitudine differiscono
            //      meno del 40% dell'altezza media di una pagina (tolleranza generosa
            //      per catturare pagine adiacenti con piccole sovrapposizioni).
            //   2. Ordina le righe per lat decrescente (nord → sud).
            //   3. All'interno di ogni riga ordina per lon crescente (ovest → est).
            var sorted    = SortPages(pages);
            var poiGroups = project.PoiGroups ?? new List<PoiGroup>();
            var percorsi  = project.Percorsi  ?? new List<Percorso>();

            // Calcola dimensioni pagina PDF
            var (pageWidthMm, pageHeightMm) = settings.GetPageDimensionsMm();
            string title = string.IsNullOrWhiteSpace(coverTitle) ? Path.GetFileNameWithoutExtension(outputPath) : coverTitle!;

            var pdfDoc = new PdfDocument();
            pdfDoc.Info.Title   = title;
            pdfDoc.Info.Creator = "StradarioApp";

            // ---------------------------------------------------------------
            // Copertina: titolo grande, prima di tutto il resto.
            // ---------------------------------------------------------------
            var coverPage = pdfDoc.AddPage();
            SetPageSize(coverPage, pageWidthMm, pageHeightMm);
            DrawCoverPage(coverPage, title, settings, percorsi);

            // ---------------------------------------------------------------
            // Pagine iniziali: "Piano di viaggio" (se il progetto ha almeno
            // una data impostata, su POI o estremi di percorso), poi l'elenco
            // dei gruppi di POI e dei percorsi (se presenti), prima
            // dell'indice. Il numero di pagine è variabile (paginazione
            // automatica), perciò la numerazione delle pagine mappa successive
            // dipende da quante pagine sono state generate.
            //
            // POI e percorsi SENZA data sono sempre elencati per intero, non
            // più filtrati per contenimento geografico nelle pagine mappa
            // (prima un POI/percorso fuori da ogni pagina spariva dal
            // gazetteer) — richiesta esplicita dell'utente, anche perché ora
            // il PDF si genera pure senza alcuna pagina definita (v. sopra),
            // nel qual caso il vecchio filtro avrebbe sempre svuotato tutto.
            // Un POI/percorso CON data è invece già per intero nel "Piano di
            // viaggio" sopra: va escluso da questi elenchi "normali", altrimenti
            // comparirebbe due volte nel PDF.
            // ---------------------------------------------------------------
            bool anyDateSet = poiGroups.Any(g => g.Items.Any(i => i.DateStart.HasValue || i.DateEnd.HasValue)) ||
                               percorsi.Any(r => r.StartDateTime.HasValue || r.EndDateTime.HasValue);

            int itineraryPageCount = 0;
            if (anyDateSet)
            {
                progress?.Invoke(0, sorted.Count + 2, "Generazione piano di viaggio...");
                itineraryPageCount = DrawItineraryPages(pdfDoc, poiGroups, percorsi, pageWidthMm, pageHeightMm);
            }

            static bool PoiIsUndated(PoiItem i) => !i.DateStart.HasValue && !i.DateEnd.HasValue;
            static bool PercorsoIsUndated(Percorso r) => !r.StartDateTime.HasValue && !r.EndDateTime.HasValue;

            bool anyUndatedPoi = poiGroups.Any(g => g.Items.Any(PoiIsUndated));
            int poiPageCount = 0;
            if (anyUndatedPoi)
            {
                progress?.Invoke(itineraryPageCount, sorted.Count + 2 + itineraryPageCount, "Generazione elenco punti di interesse...");
                poiPageCount = DrawPoiListPages(pdfDoc, poiGroups, pageWidthMm, pageHeightMm, PoiIsUndated);
            }

            bool anyUndatedPercorso = percorsi.Any(PercorsoIsUndated);
            int percorsiPageCount = 0;
            if (anyUndatedPercorso)
            {
                progress?.Invoke(itineraryPageCount + poiPageCount, sorted.Count + 2 + itineraryPageCount + poiPageCount, "Generazione elenco percorsi...");
                percorsiPageCount = DrawPercorsiListPages(pdfDoc, percorsi, pageWidthMm, pageHeightMm, PercorsoIsUndated);
            }

            // La pagina Indice elenca le pagine mappa: senza alcuna pagina
            // sarebbe solo titolo+sottotitolo e una tabella vuota — inutile,
            // richiesta esplicita dell'utente di saltarla in quel caso (il
            // resto del front-matter, POI/percorsi/overview, resta invariato).
            bool hasPages = sorted.Count > 0;
            int  indexPageCount = hasPages ? 1 : 0;

            // Le pagine mappa partono dopo: copertina, piano di viaggio, pagine POI, pagine percorsi, indice (se presente), overview
            int frontMatterPages = itineraryPageCount + poiPageCount + percorsiPageCount + indexPageCount + 2; // +2: copertina + overview
            for (int i = 0; i < sorted.Count; i++)
                sorted[i].PageNumber = i + 1 + frontMatterPages;

            int totalSteps = sorted.Count + 1 + indexPageCount + itineraryPageCount + poiPageCount + percorsiPageCount;

            // ---------------------------------------------------------------
            // Pagina indice testuale (solo se ci sono pagine mappa)
            // ---------------------------------------------------------------
            if (hasPages)
            {
                progress?.Invoke(itineraryPageCount + poiPageCount + percorsiPageCount, totalSteps, "Generazione indice...");
                var indexPage = pdfDoc.AddPage();
                SetPageSize(indexPage, pageWidthMm, pageHeightMm);
                DrawIndexPage(indexPage, sorted, title, settings);
            }

            // ---------------------------------------------------------------
            // Pagina mappa riassuntiva con tutti i rettangoli
            // ---------------------------------------------------------------
            progress?.Invoke(itineraryPageCount + poiPageCount + percorsiPageCount + indexPageCount, totalSteps, "Generazione mappa riassuntiva...");
            var overviewPage = pdfDoc.AddPage();
            SetPageSize(overviewPage, pageWidthMm, pageHeightMm);
            var overviewBitmap = await RenderOverviewAsync(sorted, poiGroups, percorsi, settings);
            DrawOverviewPage(overviewPage, overviewBitmap, sorted, poiGroups, percorsi, title, settings);
            overviewBitmap?.Dispose();

            // ---------------------------------------------------------------
            // Pagine successive: una per ogni quadrante
            // ---------------------------------------------------------------
            for (int i = 0; i < sorted.Count; i++)
            {
                var mapPage = sorted[i];
                progress?.Invoke(itineraryPageCount + poiPageCount + percorsiPageCount + indexPageCount + 1 + i, totalSteps, $"Pagina {mapPage.PageNumber}: {mapPage.Label}...");

                // Ogni pagina può avere un proprio orientamento/scala (override
                // rispetto alle impostazioni globali) — vedi MapPage.GetEffectiveSettings.
                var pageSettings = mapPage.GetEffectiveSettings(settings);
                var (pageMmW, pageMmH) = pageSettings.GetPageDimensionsMm();

                var pdfPage = pdfDoc.AddPage();
                SetPageSize(pdfPage, pageMmW, pageMmH);

                var adjacent  = FindAdjacentPages(mapPage, sorted);
                var mapBitmap = await RenderMapPageAsync(mapPage, pageSettings, poiGroups, percorsi);
                DrawMapPage(pdfPage, mapBitmap, mapPage, adjacent, pageSettings);
                mapBitmap?.Dispose();
            }

            pdfDoc.Save(outputPath);
        }

        // Imposta le dimensioni della pagina PDF in millimetri
        private void SetPageSize(PdfPage page, double widthMm, double heightMm)
        {
            page.Width  = XUnit.FromMillimeter(widthMm);
            page.Height = XUnit.FromMillimeter(heightMm);
        }

        // Ordina le pagine rispettando gli allineamenti orizzontali con tolleranza.
        // Raggruppa in "righe" le pagine i cui centri lat differiscono meno del
        // 40% dell'altezza geografica media — cattura pagine affiancate anche se
        // non perfettamente allineate. Poi ordina righe nord→sud, pagine ovest→est.
        private static List<MapPage> SortPages(List<MapPage> pages)
        {
            if (pages.Count == 0) return new List<MapPage>();

            // Altezza geografica media delle pagine (in gradi lat)
            double avgHeight = pages.Average(p => p.GeoBounds.Height);
            double tolerance = avgHeight * 0.40;

            // Raggruppa in righe: ogni riga contiene pagine con lat simile
            var rows      = new List<List<MapPage>>();
            var remaining = pages.OrderByDescending(p => p.GeoBounds.CenterLat).ToList();

            while (remaining.Count > 0)
            {
                var first  = remaining[0];
                var row    = remaining
                    .Where(p => Math.Abs(p.GeoBounds.CenterLat - first.GeoBounds.CenterLat) <= tolerance)
                    .OrderBy(p => p.GeoBounds.CenterLon)
                    .ToList();
                rows.Add(row);
                foreach (var p in row) remaining.Remove(p);
            }

            // Ordina le righe per lat del primo elemento (nord→sud)
            rows.Sort((a, b) => b[0].GeoBounds.CenterLat.CompareTo(a[0].GeoBounds.CenterLat));

            return rows.SelectMany(r => r).ToList();
        }

        // Disegna la copertina: titolo grande centrato (di default il nome
        // del file .stradario senza estensione, vedi MainWindow.OnGeneratePdf),
        // una riga sottile di separazione e un sottotitolo con scala/formato
        // e data di generazione. Stile professionale: nero, nessun corsivo,
        // nessun colore decorativo.
        private void DrawCoverPage(PdfPage page, string title, StradarioSettings settings, List<Percorso> percorsi)
        {
            using var gfx = XGraphics.FromPdfPage(page);
            double w = page.Width.Point;
            double h = page.Height.Point;

            gfx.DrawRectangle(XBrushes.White, 0, 0, w, h);

            var titleFont    = new XFont("Arial", 28, XFontStyle.Bold);
            var subtitleFont = new XFont("Arial", 11);
            var footerFont   = new XFont("Arial", 8);

            string subtitle = $"Scala {settings.GetScaleLabel()}  |  {settings.PageSize} {settings.Orientation}  |  {DateTime.Now:d MMMM yyyy}";

            // Se ci sono percorsi da mostrare, la copertina si divide in due
            // metà: titolo/sottotitolo compressi nella metà superiore, mini-
            // mappa schematica (confini/coste + percorsi + città maggiori,
            // vedi DrawLocatorMap) nella metà inferiore, SENZA bordo intorno
            // all'immagine (richiesta esplicita dell'utente) — a differenza
            // di ogni altra mappa nel PDF, che ha sempre un riquadro nero
            // attorno. Senza percorsi, resta il layout originale a
            // tutta pagina con titolo centrato verticalmente.
            if (percorsi.Count > 0 &&
                CalcOverallBounds(new List<MapPage>(), new List<PoiGroup>(), percorsi) is { } locatorBounds)
            {
                // La metà superiore (titolo/sottotitolo) è più corta di una
                // vera metà pagina: cede il 20% del suo spazio (che restava
                // comunque vuoto sopra/sotto il testo) alla mappa sottostante,
                // che così viene più grande — richiesta esplicita dell'utente.
                double topHalfH = h / 2.0 * 0.8;
                double centerY  = topHalfH * 0.5;

                gfx.DrawString(title, titleFont, XBrushes.Black,
                    new XRect(40, centerY - 34, w - 80, 50), XStringFormats.Center);

                double ruleY = centerY + 20;
                gfx.DrawLine(XPens.Black, w * 0.28, ruleY, w * 0.72, ruleY);

                gfx.DrawString(subtitle, subtitleFont, XBrushes.Black,
                    new XRect(40, ruleY + 12, w - 80, 20), XStringFormats.Center);

                const double mapMarginX   = 24;
                const double footerH      = 20;
                double mapTop    = topHalfH + 8;
                double mapBottom = h - footerH;
                var locatorRect = new XRect(mapMarginX, mapTop, w - 2 * mapMarginX, mapBottom - mapTop);
                DrawLocatorMap(gfx, locatorRect, locatorBounds, percorsi, drawBorder: false);

                gfx.DrawString("StradarioApp", footerFont, XBrushes.Black,
                    new XRect(0, h - footerH, w, 16), XStringFormats.BottomCenter);
            }
            else
            {
                double centerY = h * 0.42;

                gfx.DrawString(title, titleFont, XBrushes.Black,
                    new XRect(40, centerY - 40, w - 80, 60), XStringFormats.Center);

                double ruleY = centerY + 30;
                gfx.DrawLine(XPens.Black, w * 0.28, ruleY, w * 0.72, ruleY);

                gfx.DrawString(subtitle, subtitleFont, XBrushes.Black,
                    new XRect(40, ruleY + 14, w - 80, 20), XStringFormats.Center);

                gfx.DrawString("StradarioApp", footerFont, XBrushes.Black,
                    new XRect(0, h - 40, w, 16), XStringFormats.BottomCenter);
            }
        }

        // Disegna la pagina indice.
        // Colonne: Etichetta (stretta) | Centro (stretta) | Descrizione (ampia, 2 righe)
        // Senza colonna N° come da richiesta.
        private void DrawIndexPage(PdfPage page, List<MapPage> sortedPages,
            string title, StradarioSettings settings)
        {
            using var gfx = XGraphics.FromPdfPage(page);
            double w = page.Width.Point;
            double h = page.Height.Point;

            gfx.DrawRectangle(XBrushes.White, 0, 0, w, h);

            // Titolo
            var titleFont = new XFont("Arial", 16, XFontStyle.Bold);
            gfx.DrawString(title, titleFont, XBrushes.Black,
                new XRect(0, 18, w, 36), XStringFormats.TopCenter);

            // Sottotitolo
            var subFont   = new XFont("Arial", 9);
            string sub    = $"Scala {settings.GetScaleLabel()}  |  {settings.PageSize} {settings.Orientation}  |  {settings.Dpi} DPI";
            gfx.DrawString(sub, subFont, XBrushes.Black,
                new XRect(0, 46, w, 16), XStringFormats.TopCenter);

            var cellFont  = new XFont("Arial", 8);
            var boldFont  = new XFont("Arial", 8, XFontStyle.Bold);

            double margin     = 24;
            double tableTop   = 72;
            double tableWidth = w - 2 * margin;

            // Larghezze colonne: Etichetta 10%, Centro 22%, Descrizione resto
            double colLabel  = tableWidth * 0.10;
            double colCenter = tableWidth * 0.22;
            double colDesc   = tableWidth - colLabel - colCenter;

            double xLabel  = margin;
            double xCenter = margin + colLabel;
            double xDesc   = margin + colLabel + colCenter;

            double rowH1 = 13; // riga singola (intestazione)
            double rowH2 = 22; // riga doppia (descrizione su 2 righe)

            // Intestazione
            gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(220, 230, 245)), margin, tableTop, tableWidth, rowH1);
            gfx.DrawString("Etichetta", boldFont, XBrushes.Black,
                new XRect(xLabel + 2,  tableTop + 2, colLabel  - 4, rowH1), XStringFormats.TopLeft);
            gfx.DrawString("Centro",   boldFont, XBrushes.Black,
                new XRect(xCenter + 2, tableTop + 2, colCenter - 4, rowH1), XStringFormats.TopLeft);
            gfx.DrawString("Descrizione", boldFont, XBrushes.Black,
                new XRect(xDesc + 2,   tableTop + 2, colDesc   - 4, rowH1), XStringFormats.TopLeft);
            gfx.DrawLine(XPens.DarkGray, margin, tableTop + rowH1, margin + tableWidth, tableTop + rowH1);

            double y = tableTop + rowH1;

            for (int i = 0; i < sortedPages.Count; i++)
            {
                var p = sortedPages[i];

                // Riga ha sempre altezza doppia: la colonna Centro disegna
                // lon/lat su due righe corte indipendentemente dalla presenza
                // di una descrizione, quindi rowH1 non basterebbe mai a contenerle.
                bool hasDesc  = !string.IsNullOrWhiteSpace(p.Description);
                double rh     = rowH2;

                // Controlla se entra nella pagina
                if (y + rh > h - margin) break;

                // Sfondo alternato
                if (i % 2 == 0)
                    gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(248, 248, 252)),
                        margin, y, tableWidth, rh);

                // Etichetta: fino a 2 righe (colLabel è stretta, 10% della
                // tabella — a riga singola fissa un'etichetta anche solo
                // moderatamente lunga usciva dalla colonna senza alcun
                // adattamento). Stesso schema "wrap reale su 2 righe + ellissi"
                // già usato sotto per la descrizione.
                DrawWrappedTwoLines(gfx, p.Label, cellFont, xLabel + 2, y + 1, colLabel - 4);

                // Centro: lon/lat su due righe corte
                gfx.DrawString($"{p.GeoBounds.CenterLon:F3}°", cellFont, XBrushes.Black,
                    new XRect(xCenter + 2, y + 1,     colCenter - 4, 10), XStringFormats.TopLeft);
                gfx.DrawString($"{p.GeoBounds.CenterLat:F3}°", cellFont, XBrushes.Black,
                    new XRect(xCenter + 2, y + 1 + 11, colCenter - 4, 10), XStringFormats.TopLeft);

                // Descrizione: fino a 2 righe, con wrap reale (basato sulla
                // larghezza effettiva della colonna, non un taglio a
                // conteggio di caratteri fisso come prima — che poteva
                // tagliare a metà parola o, con un font/colonna più larghi
                // del previsto, sprecare spazio senza motivo).
                if (hasDesc)
                    DrawWrappedTwoLines(gfx, p.Description, cellFont, xDesc + 2, y + 1, colDesc - 4);

                // Separatore riga
                gfx.DrawLine(new XPen(XColor.FromArgb(220, 220, 220)),
                    margin, y + rh, margin + tableWidth, y + rh);

                y += rh;
            }

            // Bordo tabella
            gfx.DrawRectangle(XPens.Gray, margin, tableTop, tableWidth, y - tableTop);

            // Separatori colonne verticali
            var colPen = new XPen(XColor.FromArgb(180, 180, 180));
            gfx.DrawLine(colPen, xCenter, tableTop, xCenter, y);
            gfx.DrawLine(colPen, xDesc,   tableTop, xDesc,   y);
        }

        // Mini-mappa schematica: confini nazionali/coste (WorldBordersService,
        // Natural Earth 1:110m) come terra grigio chiarissimo + contorni
        // sottili, nome nazione come watermark al centro dell'area
        // visualizzata, percorsi sopra, etichette (percorsi + città maggiori
        // via CityDatabase) SEMPRE disegnate per ultime, con alone bianco,
        // così restano leggibili sopra qualunque cosa. NON usa tile OSM né
        // lo zoom-based GeoToPdf dell'overview: proiezione lineare
        // fit-to-rect (GeoUtils.GeoToPixelLinear), perché qui non c'è uno
        // sfondo raster da allineare, solo geometria vettoriale.
        private void DrawLocatorMap(XGraphics gfx, XRect targetRect, GeoRect bounds, List<Percorso> percorsi, bool drawBorder = true)
        {
            gfx.Save();
            gfx.IntersectClip(targetRect);

            gfx.DrawRectangle(XBrushes.White, targetRect);

            (double x, double y) Project(double lon, double lat)
            {
                var (px, py) = GeoUtils.GeoToPixelLinear(lon, lat, bounds, targetRect.Width, targetRect.Height);
                return (targetRect.X + px, targetRect.Y + py);
            }

            // Un anello geograficamente lontano da bounds va scartato PRIMA
            // di proiettarlo: alcuni paesi (Russia, Fiji, USA via Alaska...)
            // attraversano l'antimeridiano, quindi il bbox del intero
            // poligono copre quasi tutte le longitudini pur avendo ogni
            // singolo anello ben localizzato altrove — un filtro solo
            // per-poligono lascerebbe passare anelli lontanissimi, con
            // rischio di linee spurie che "attraversano" per caso l'area
            // visibile.
            bool RingInBounds(List<(double Lon, double Lat)> ring, out double rMinLon, out double rMaxLon, out double rMinLat, out double rMaxLat)
            {
                rMinLon = ring.Min(p => p.Lon); rMaxLon = ring.Max(p => p.Lon);
                rMinLat = ring.Min(p => p.Lat); rMaxLat = ring.Max(p => p.Lat);
                return !(rMaxLon < bounds.MinLon || rMinLon > bounds.MaxLon ||
                         rMaxLat < bounds.MinLat || rMinLat > bounds.MaxLat);
            }

            var visiblePolys = WorldBordersService.GetPolygonsInBounds(bounds).ToList();

            // --- Terra (riempimento grigio chiarissimo) ----------------------
            var landBrush = new XSolidBrush(XColor.FromArgb(255, 238, 238, 238));
            foreach (var poly in visiblePolys)
            {
                var path = new XGraphicsPath();
                bool any = false;
                foreach (var ring in poly.Rings)
                {
                    if (ring.Count < 3 || !RingInBounds(ring, out _, out _, out _, out _)) continue;
                    var pts = new XPoint[ring.Count];
                    for (int i = 0; i < ring.Count; i++)
                    {
                        var (px, py) = Project(ring[i].Lon, ring[i].Lat);
                        pts[i] = new XPoint(px, py);
                    }
                    path.AddPolygon(pts);
                    any = true;
                }
                if (any) gfx.DrawPath(landBrush, path);
            }

            // --- Laghi (riempimento azzurro chiaro + contorno sottile) -------
            // Stesso dataset/precisione dei confini (Natural Earth 1:110m,
            // WaterFeaturesService) — solo i grandi laghi rilevanti a scala
            // mondiale. Disegnati PRIMA dei confini così un confine che
            // attraversa un lago resta visibile sopra il riempimento azzurro.
            var lakeBrush = new XSolidBrush(XColor.FromArgb(255, 202, 222, 245));
            var lakePen   = new XPen(XColor.FromArgb(255, 150, 185, 225), 0.4);
            var visibleLakes = WaterFeaturesService.GetLakesInBounds(bounds).ToList();
            foreach (var lake in visibleLakes)
            {
                var path = new XGraphicsPath();
                bool any = false;
                foreach (var ring in lake.Rings)
                {
                    if (ring.Count < 3 || !RingInBounds(ring, out _, out _, out _, out _)) continue;
                    var pts = new XPoint[ring.Count];
                    for (int i = 0; i < ring.Count; i++)
                    {
                        var (px, py) = Project(ring[i].Lon, ring[i].Lat);
                        pts[i] = new XPoint(px, py);
                    }
                    path.AddPolygon(pts);
                    any = true;
                }
                if (any) gfx.DrawPath(lakeBrush, path);
            }
            // Contorno sopra il riempimento (altrimenti resterebbe coperto,
            // essendo il riempimento opaco) — stesso schema a due passate di
            // terra/confini poco sotto.
            foreach (var lake in visibleLakes)
            {
                foreach (var ring in lake.Rings)
                {
                    if (ring.Count < 2 || !RingInBounds(ring, out _, out _, out _, out _)) continue;
                    var pts = new XPoint[ring.Count];
                    for (int i = 0; i < ring.Count; i++)
                    {
                        var (px, py) = Project(ring[i].Lon, ring[i].Lat);
                        pts[i] = new XPoint(px, py);
                    }
                    gfx.DrawLines(lakePen, pts);
                    gfx.DrawLine(lakePen, pts[pts.Length - 1], pts[0]);
                }
            }

            // --- Fiumi principali (linee azzurre) -----------------------------
            var riverPen = new XPen(XColor.FromArgb(255, 130, 170, 220), 0.7);
            var visibleRivers = WaterFeaturesService.GetRiversInBounds(bounds).ToList();
            foreach (var river in visibleRivers)
            {
                foreach (var line in river.Lines)
                {
                    if (line.Count < 2 || !RingInBounds(line, out _, out _, out _, out _)) continue;
                    var pts = new XPoint[line.Count];
                    for (int i = 0; i < line.Count; i++)
                    {
                        var (px, py) = Project(line[i].Lon, line[i].Lat);
                        pts[i] = new XPoint(px, py);
                    }
                    gfx.DrawLines(riverPen, pts);
                }
            }

            // --- Confini/coste -----------------------------------------------
            var borderPen = new XPen(XColor.FromArgb(255, 160, 160, 160), 0.5);
            foreach (var poly in visiblePolys)
            {
                foreach (var ring in poly.Rings)
                {
                    if (ring.Count < 2 || !RingInBounds(ring, out _, out _, out _, out _)) continue;

                    var pts = new XPoint[ring.Count];
                    for (int i = 0; i < ring.Count; i++)
                    {
                        var (px, py) = Project(ring[i].Lon, ring[i].Lat);
                        pts[i] = new XPoint(px, py);
                    }
                    gfx.DrawLines(borderPen, pts);
                    gfx.DrawLine(borderPen, pts[pts.Length - 1], pts[0]); // chiude l'anello
                }
            }

            // --- Nome nazione come watermark -----------------------------
            // Un solo nome per nazione, posizionato al centro della porzione
            // di bbox che ricade dentro l'area visualizzata (non il baricentro
            // reale del poligono, che potrebbe cadere fuori vista per un
            // paese solo parzialmente inquadrato) — scartate le nazioni la
            // cui porzione visibile è marginale (bordo/angolo), per non
            // affollare la mappa di nomi poco significativi qui.
            //
            // Il bbox usato è quello degli anelli VICINI a bounds (già
            // filtrati da RingInBounds), non poly.Bbox (bbox dell'INTERO
            // poligono): alcune nazioni hanno territori d'oltremare o
            // attraversano l'antimeridiano (Russia, Francia...), quindi il
            // loro bbox complessivo è enorme e "contiene" quasi ogni vista
            // nel mondo — con poly.Bbox, la Russia risultava sempre
            // sovrapposta all'Italia (bug reale visto in un rendering di
            // prova: "Russia" e "France" disegnati uno sopra l'altro esatto
            // al centro di una vista su Roma-Firenze-Milano).
            var countryFont  = new XFont("Arial", 12, XFontStyle.Bold);
            var countryBrush = new XSolidBrush(XColor.FromArgb(255, 190, 190, 190));
            double viewArea = bounds.Width * bounds.Height;
            foreach (var poly in visiblePolys)
            {
                if (string.IsNullOrWhiteSpace(poly.Name)) continue;

                double localMinLon = double.MaxValue, localMaxLon = double.MinValue;
                double localMinLat = double.MaxValue, localMaxLat = double.MinValue;
                bool anyLocalRing = false;
                foreach (var ring in poly.Rings)
                {
                    if (ring.Count < 2 || !RingInBounds(ring, out var rMinLon, out var rMaxLon, out var rMinLat, out var rMaxLat)) continue;
                    localMinLon = Math.Min(localMinLon, rMinLon); localMaxLon = Math.Max(localMaxLon, rMaxLon);
                    localMinLat = Math.Min(localMinLat, rMinLat); localMaxLat = Math.Max(localMaxLat, rMaxLat);
                    anyLocalRing = true;
                }
                if (!anyLocalRing) continue;

                double ovMinLon = Math.Max(localMinLon, bounds.MinLon);
                double ovMaxLon = Math.Min(localMaxLon, bounds.MaxLon);
                double ovMinLat = Math.Max(localMinLat, bounds.MinLat);
                double ovMaxLat = Math.Min(localMaxLat, bounds.MaxLat);
                double ovW = ovMaxLon - ovMinLon, ovH = ovMaxLat - ovMinLat;
                if (ovW <= 0 || ovH <= 0 || ovW * ovH < viewArea * 0.08) continue;

                var (cx, cy) = Project((ovMinLon + ovMaxLon) / 2.0, (ovMinLat + ovMaxLat) / 2.0);
                var size = gfx.MeasureString(poly.Name, countryFont);
                gfx.DrawString(poly.Name, countryFont, countryBrush,
                    new XRect(cx - size.Width / 2, cy - size.Height / 2, size.Width, size.Height), XStringFormats.Center);
            }

            // --- Percorsi (solo linee: le etichette si disegnano per ultime) --
            var routePens = new Dictionary<Percorso, XColor>();
            foreach (var route in percorsi)
            {
                if (route.Points.Count == 0) continue;
                var color = PercorsoRenderer.ParseColor(route.ColorHex);
                var routeColor = XColor.FromArgb(255, color.Red, color.Green, color.Blue);
                routePens[route] = routeColor;

                var pts = new XPoint[route.Points.Count];
                for (int i = 0; i < route.Points.Count; i++)
                {
                    var (px, py) = Project(route.Points[i].Lon, route.Points[i].Lat);
                    pts[i] = new XPoint(px, py);
                }
                if (pts.Length >= 2) gfx.DrawLines(new XPen(routeColor, 1.4), pts);
            }

            // --- Città maggiori (solo puntino: il nome si disegna per ultimo) -
            // Soglia adattiva per popolazione, non un conteggio fisso: 100.000
            // abitanti di default, ma se in questo scorcio di mondo risultassero
            // più di 20 città (es. una vista molto ampia su un'area densamente
            // urbanizzata) la soglia sale a 500.000 — altrimenti la mappa si
            // riempirebbe di puntini/etichette illeggibili. Richiesta esplicita
            // dell'utente.
            const long CityPopulationThreshold      = 100_000;
            const long CityPopulationThresholdDense  = 500_000;
            const int  CityCountBeforeRaisingThreshold = 20;
            var cityDotBrush = new XSolidBrush(XColor.FromArgb(255, 80, 80, 80));
            var cities = CityDatabase.FindCitiesAbovePopulation(bounds, CityPopulationThreshold);
            if (cities.Count > CityCountBeforeRaisingThreshold)
                cities = CityDatabase.FindCitiesAbovePopulation(bounds, CityPopulationThresholdDense);
            foreach (var city in cities)
            {
                var (x, y) = Project(city.Lon, city.Lat);
                gfx.DrawEllipse(cityDotBrush, x - 1.2, y - 1.2, 2.4, 2.4);
            }

            // --- Etichette (SEMPRE per ultime, alone bianco) ------------------
            // Simula un vero alone bianco disegnando il testo 8 volte,
            // spostato di ±1pt in ogni direzione, prima del testo colorato
            // finale — XGraphics/PdfSharpCore non ha uno stroke di testo
            // nativo (stesso schema di DrawOverviewPage.DrawHaloString).
            var shadowBrush = new XSolidBrush(XColor.FromArgb(255, 255, 255, 255));
            void DrawHaloString(string s, XFont font, XBrush brush, XRect rect, XStringFormat format)
            {
                foreach (var (dx, dy) in HaloOffsets)
                    gfx.DrawString(s, font, shadowBrush, new XRect(rect.X + dx, rect.Y + dy, rect.Width, rect.Height), format);
                gfx.DrawString(s, font, brush, rect, format);
            }

            var routeLabelFont = new XFont("Arial", 6.5, XFontStyle.Bold);
            var cityFont       = new XFont("Arial", 6);

            // Decluttering minimale: un rettangolo occupato per etichetta già
            // piazzata, le successive che si sovrappongono vengono saltate
            // (niente riposizionamento a più candidati come nell'overview —
            // qui gli elementi sono pochi, non ne vale la pena).
            var labelRects = new List<XRect>();
            bool TryReserve(XRect r)
            {
                foreach (var occ in labelRects)
                    if (occ.IntersectsWith(r)) return false;
                labelRects.Add(r);
                return true;
            }

            foreach (var route in percorsi)
            {
                if (route.Points.Count == 0 || !routePens.TryGetValue(route, out var routeColor)) continue;

                var (cLon, cLat) = GeoUtils.PolylineCentroid(route.Points);
                var (cx, cy) = Project(cLon, cLat);

                var size = gfx.MeasureString(route.Label, routeLabelFont);
                var labelRect = new XRect(cx - size.Width / 2, cy - size.Height / 2, size.Width, size.Height);
                if (TryReserve(labelRect))
                    DrawHaloString(route.Label, routeLabelFont, new XSolidBrush(routeColor), labelRect, XStringFormats.Center);
            }

            foreach (var city in cities)
            {
                var (x, y) = Project(city.Lon, city.Lat);
                var size = gfx.MeasureString(city.Name, cityFont);
                var labelRect = new XRect(x + 3, y - size.Height / 2, size.Width, size.Height);
                if (TryReserve(labelRect))
                    DrawHaloString(city.Name, cityFont, XBrushes.Black, labelRect, XStringFormats.CenterLeft);
            }

            // --- Nomi di laghi/fiumi (priorità più bassa: solo dove c'è ancora
            // spazio libero dopo percorsi/città, riservato per primi sopra) ---
            var waterLabelFont  = new XFont("Arial", 6, XFontStyle.Italic);
            var waterLabelBrush = new XSolidBrush(XColor.FromArgb(255, 95, 135, 180));

            foreach (var lake in visibleLakes)
            {
                if (string.IsNullOrWhiteSpace(lake.Name)) continue;

                double lMinLon = double.MaxValue, lMaxLon = double.MinValue;
                double lMinLat = double.MaxValue, lMaxLat = double.MinValue;
                bool anyRing = false;
                foreach (var ring in lake.Rings)
                {
                    if (ring.Count < 2 || !RingInBounds(ring, out var rMinLon, out var rMaxLon, out var rMinLat, out var rMaxLat)) continue;
                    lMinLon = Math.Min(lMinLon, rMinLon); lMaxLon = Math.Max(lMaxLon, rMaxLon);
                    lMinLat = Math.Min(lMinLat, rMinLat); lMaxLat = Math.Max(lMaxLat, rMaxLat);
                    anyRing = true;
                }
                if (!anyRing) continue;

                double lcLon = (Math.Max(lMinLon, bounds.MinLon) + Math.Min(lMaxLon, bounds.MaxLon)) / 2.0;
                double lcLat = (Math.Max(lMinLat, bounds.MinLat) + Math.Min(lMaxLat, bounds.MaxLat)) / 2.0;
                var (lx, ly) = Project(lcLon, lcLat);
                var size = gfx.MeasureString(lake.Name, waterLabelFont);
                var labelRect = new XRect(lx - size.Width / 2, ly - size.Height / 2, size.Width, size.Height);
                if (TryReserve(labelRect))
                    DrawHaloString(lake.Name, waterLabelFont, waterLabelBrush, labelRect, XStringFormats.Center);
            }

            foreach (var river in visibleRivers)
            {
                if (string.IsNullOrWhiteSpace(river.Name)) continue;

                // Etichetta sul punto medio del segmento visibile più lungo
                // (un fiume può attraversare bounds solo in parte).
                List<(double Lon, double Lat)>? bestVisible = null;
                foreach (var line in river.Lines)
                {
                    var visible = line.Where(p => p.Lon >= bounds.MinLon && p.Lon <= bounds.MaxLon &&
                                                   p.Lat >= bounds.MinLat && p.Lat <= bounds.MaxLat).ToList();
                    if (visible.Count < 2) continue;
                    if (bestVisible == null || visible.Count > bestVisible.Count) bestVisible = visible;
                }
                if (bestVisible == null) continue;

                var mid = bestVisible[bestVisible.Count / 2];
                var (rx, ry) = Project(mid.Lon, mid.Lat);
                var size = gfx.MeasureString(river.Name, waterLabelFont);
                var labelRect = new XRect(rx - size.Width / 2, ry - size.Height / 2, size.Width, size.Height);
                if (TryReserve(labelRect))
                    DrawHaloString(river.Name, waterLabelFont, waterLabelBrush, labelRect, XStringFormats.Center);
            }

            gfx.Restore();
            if (drawBorder)
                gfx.DrawRectangle(XPens.Gray, targetRect);
        }

        // Registra un link cliccabile per un rettangolo espresso in
        // coordinate XGraphics (Y dall'alto, come tutto il resto del
        // disegno) — page.AddWebLink/PdfRectangle si aspettano invece lo
        // spazio PDF nativo (Y dal basso): senza il ribaltamento qui sotto
        // l'area cliccabile finiva spostata di parecchi centimetri rispetto
        // al testo del link effettivamente disegnato (bug reale, verificato
        // ispezionando il /Rect di un'annotazione generata a mano).
        private static void AddWebLinkFlipped(PdfPage page, double pageHeight, XRect rect, string url)
        {
            var flipped = new XRect(rect.X, pageHeight - rect.Y - rect.Height, rect.Width, rect.Height);
            page.AddWebLink(new PdfRectangle(flipped), url);
        }

        // Spezza un testo in più righe che entrano in maxWidth (word-wrap
        // greedy: aggiunge parole finché stanno nella larghezza, altrimenti
        // va a capo). Usata per le descrizioni di gruppi POI/percorsi/singoli
        // POI nelle pagine elenco: senza wrap una descrizione lunga finiva
        // tagliata a bordo pagina invece di andare a capo.
        private static List<string> WrapText(XGraphics gfx, string text, XFont font, double maxWidth)
        {
            // I newline letterali (es. tag OSM multipli uniti con "\n" in
            // BuildOsmTagsString) non sono interpretati da XGraphics.DrawString
            // come "a capo": il carattere finiva disegnato come glifo (un
            // quadratino "tofu", Arial non lo mappa) in mezzo al testo. Li
            // normalizziamo a "; " prima dello split-by-space che segue.
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\r\n|\r|\n", "; ");
            var lines = new List<string>();
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var current = "";
            foreach (var word in words)
            {
                string candidate = current.Length == 0 ? word : current + " " + word;
                if (gfx.MeasureString(candidate, font).Width > maxWidth && current.Length > 0)
                {
                    lines.Add(current);
                    current = word;
                }
                else
                {
                    current = candidate;
                }
            }
            if (current.Length > 0) lines.Add(current);
            return lines;
        }

        // Disegna un testo su un massimo di 2 righe (wrap reale via WrapText,
        // non un taglio a conteggio di caratteri fisso) dentro una cella di
        // altezza fissa a due righe da 11pt — usata nella tabella indice
        // pagine per etichetta e descrizione. Se il testo eccede le 2 righe,
        // la seconda viene troncata con "…" invece di sparire silenziosamente.
        private static void DrawWrappedTwoLines(XGraphics gfx, string text, XFont font, double x, double y, double maxWidth)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            // Cella di appena 2 righe con troncamento: non lo spazio per un
            // vero rendering Markdown a più stili (link/liste/titoli) come
            // nelle pagine elenco — qui basta appiattire i marcatori (stesso
            // trattamento "povero" dei tooltip, MarkdownPlainText) così
            // almeno non compaiono asterischi/simboli grezzi in vista.
            string flat = string.Join(" ", MarkdownPlainText.Flatten(text));
            var lines = WrapText(gfx, flat, font, maxWidth);
            for (int i = 0; i < Math.Min(2, lines.Count); i++)
            {
                string line = lines[i];
                if (i == 1 && lines.Count > 2)
                    line = TruncateToWidth(gfx, line + "…", font, maxWidth);
                gfx.DrawString(line, font, XBrushes.Black,
                    new XRect(x, y + i * 11, maxWidth, 10), XStringFormats.TopLeft);
            }
        }

        // Accorcia un testo su UNA riga per farlo entrare in maxWidth,
        // troncando carattere per carattere e aggiungendo "…" — usata dove
        // il layout richiede una riga singola (non c'è spazio per andare a
        // capo, es. celle strette o etichette su mappa) invece del wrap
        // multi-riga di WrapText sopra.
        private static string TruncateToWidth(XGraphics gfx, string text, XFont font, double maxWidth)
        {
            if (string.IsNullOrEmpty(text) || gfx.MeasureString(text, font).Width <= maxWidth)
                return text;
            const string ellipsis = "…";
            string result = text;
            while (result.Length > 0 && gfx.MeasureString(result + ellipsis, font).Width > maxWidth)
                result = result[..^1];
            return result.Length > 0 ? result + ellipsis : ellipsis;
        }

        // Riduce la dimensione di un font (fino a minSize) finché `text` entra
        // su una riga in maxWidth — usata per etichette a riga singola in aree
        // strette (bordi pagina, mappa riassuntiva) dove prima un font fisso
        // poteva uscire dai bordi senza alcun adattamento. Se anche a minSize
        // il testo non entra, il chiamante deve troncare col risultato (v.
        // FitTextSingleLine sotto, che combina le due cose).
        private static XFont ShrinkFontToFit(XGraphics gfx, string text, XFont font, double maxWidth, double minSize)
        {
            double size = font.Size;
            var fitted = font;
            while (size > minSize && gfx.MeasureString(text, fitted).Width > maxWidth)
            {
                size = Math.Max(minSize, size - 0.5);
                fitted = new XFont(font.Name, size, font.Style);
            }
            return fitted;
        }

        // Combina ShrinkFontToFit + TruncateToWidth: prima prova a rimpicciolire
        // il font fino a minSize, poi — se il testo ancora non entra — lo
        // tronca con l'ellissi alla dimensione minima raggiunta. Garantisce
        // che il testo restituito entri sempre in maxWidth su una riga.
        private static (XFont Font, string Text) FitTextSingleLine(XGraphics gfx, string text, XFont font, double maxWidth, double minSize)
        {
            var fitted = ShrinkFontToFit(gfx, text, font, maxWidth, minSize);
            string fittedText = gfx.MeasureString(text, fitted).Width > maxWidth
                ? TruncateToWidth(gfx, text, fitted, maxWidth)
                : text;
            return (fitted, fittedText);
        }

        // Disegna il "Piano di viaggio": la sequenza cronologica unificata di
        // tutti i POI e gli estremi di percorso (partenza/arrivo) che hanno
        // una data impostata, più — in coda, per esplicita scelta di design
        // (a differenza dell'albero di navigazione, dove i non datati vanno
        // in testa) — tutti gli elementi senza data. Chiamata solo se il
        // progetto ha almeno una data impostata da qualche parte (v.
        // GenerateAsync): un progetto senza date non genera questa sezione,
        // zero impatto sul PDF prodotto prima di questa funzionalità.
        private int DrawItineraryPages(PdfDocument pdfDoc, List<PoiGroup> poiGroups, List<Percorso> percorsi,
            double pageWidthMm, double pageHeightMm)
        {
            const double margin      = 24;
            const double rowH        = 18;
            const double descRowH    = 10;
            const double iconSize    = 14;
            const double nestedIconSize = 12;
            const double nestedRowH     = 14;
            const double nestedDescRowH = 9;

            var titleFont     = new XFont("Arial", 16, XFontStyle.Bold);
            var descFont      = new XFont("Arial", 6.5, XFontStyle.Regular);
            var dateFont      = descFont;
            var labelFont     = descFont;
            var nestedFont    = new XFont("Arial", 6.5, XFontStyle.Regular);
            var nestedDescFont = new XFont("Arial", 6, XFontStyle.Italic);
            var dayHeaderFont      = new XFont("Arial", 11, XFontStyle.Bold);
            var headerUnderlinePen = new XPen(XColor.FromArgb(160, 160, 160), 0.75);
            const double headerRowH    = 16;
            const double groupGapAbove = 10;

            var iconCache = new Dictionary<PoiIconType, XImage>();
            XImage GetIcon(PoiIconType icon)
            {
                if (iconCache.TryGetValue(icon, out var cached)) return cached;
                using var bmp = PoiIconRenderer.RenderToBitmap(icon, 48);
                using var ms  = new MemoryStream();
                bmp.Encode(ms, SKEncodedImageFormat.Png, 100);
                ms.Position = 0;
                var xImg = XImage.FromStream(() => new MemoryStream(ms.ToArray()));
                iconCache[icon] = xImg;
                return xImg;
            }

            var entries = ItineraryOrdering.BuildItineraryEntries(poiGroups, percorsi);
            if (entries.Count == 0) return 0;

            int pageCount = 0;
            XGraphics? gfx = null;
            PdfPage? currentPage = null;
            double w = 0, h = 0, tableWidth = 0, y = 0;

            void NewPage()
            {
                var page = pdfDoc.AddPage();
                currentPage = page;
                SetPageSize(page, pageWidthMm, pageHeightMm);
                gfx = XGraphics.FromPdfPage(page);
                w   = page.Width.Point;
                h   = page.Height.Point;
                gfx.DrawRectangle(XBrushes.White, 0, 0, w, h);
                tableWidth = w - 2 * margin;
                pageCount++;

                string title = pageCount == 1 ? "Piano di viaggio" : "Piano di viaggio - segue";
                gfx.DrawString(title, titleFont, XBrushes.Black,
                    new XRect(0, 18, w, 26), XStringFormats.TopCenter);

                y = 18 + 20;

                // Numero di pagina in fondo, MAI sulla prima (è la copertina
                // della sezione) — riparte da 1 dalla seconda.
                if (pageCount > 1)
                    gfx.DrawString((pageCount - 1).ToString(), descFont, XBrushes.Black,
                        new XRect(0, h - 20, w, 14), XStringFormats.BottomCenter);
            }

            NewPage();

            // Colonna ora larga solo quanto serve a "HH:mm" — la data vive
            // ora nell'intestazione di giornata (sotto), non più per-riga.
            const double timeColPadding  = 4;
            const double timeColMinWidth = 24;
            double timeColWidth = Math.Max(timeColMinWidth, gfx!.MeasureString("00:00", dateFont).Width + timeColPadding);

            // Riga sottile che separa la colonna ora dall'icona/etichetta —
            // stesso grigio chiaro usato altrove per i separatori di colonna
            // (v. DrawPercorsiListPages). Interrotta durante le intestazioni
            // di giornata (FlushColumnLine) così non attraversa il testo, e
            // ricomincia da capo a ogni cambio pagina.
            var timeColSepPen = new XPen(XColor.FromArgb(200, 200, 200), 0.5);
            double timeColLineX = margin + timeColWidth - 2;
            double lineTopY = y;

            void FlushColumnLine()
            {
                if (gfx != null && y > lineTopY)
                    gfx.DrawLine(timeColSepPen, timeColLineX, lineTopY, timeColLineX, y);
            }

            DateTime? currentGroupDay = null;

            // "Dove sono" quel giorno (v. DayLocation), in coda all'intestazione.
            string DayHeaderText(DateTime day)
            {
                string header = ItineraryOrdering.FormatDayHeader(day);
                string? place = DayLocation.Describe(day, poiGroups, percorsi);
                return place == null ? header : $"{header}   {place}";
            }

            // Schizzo della giornata, in alto a destra: finché si scrive al
            // suo fianco (y < mapBottom) il testo va a capo prima di lui.
            DayMapSketch? daySketch = null;
            double mapBottom = 0;
            double MapReserve() => y < mapBottom ? DayMapSketch.Width + 10 : 0;

            void PageBreak()
            {
                mapBottom = 0;
                FlushColumnLine();
                NewPage();
                lineTopY = y;
                if (currentGroupDay.HasValue)
                    DrawGroupHeader(currentGroupDay.Value, continued: true);
            }

            void DrawGroupHeader(DateTime day, bool continued, double contentH = rowH)
            {
                FlushColumnLine();
                // Riserva spazio anche per almeno una riga di contenuto sotto
                // l'intestazione (rowH), non solo per l'intestazione stessa:
                // altrimenti l'intestazione veniva disegnata orfana in fondo
                // pagina (nessuna voce ci stava sotto), la prima voce andava
                // comunque a capo pagina, e lì l'intestazione veniva
                // ridisegnata come "(segue)" pur non essendo mai davvero
                // "cominciata" — bug reale segnalato dall'utente. Quando
                // scatta qui, si passa pagina PRIMA di scrivere qualunque
                // cosa: niente PageBreak() (che disegnerebbe sempre
                // "(segue)"), la nuova pagina ha la prima vera apparizione.
                if (!continued && y + groupGapAbove + headerRowH + contentH > h - margin)
                {
                    NewPage();
                    lineTopY = y;
                }
                if (!continued) y += groupGapAbove;

                bool isSunday = day.DayOfWeek == DayOfWeek.Sunday;
                string headerText = continued
                    ? $"{DayHeaderText(day)} - segue"
                    : DayHeaderText(day);
                gfx!.DrawString(headerText, dayHeaderFont, isSunday ? XBrushes.DarkRed : XBrushes.Black,
                    new XRect(margin, y, tableWidth, headerRowH), XStringFormats.TopLeft);
                y += headerRowH;
                gfx.DrawLine(headerUnderlinePen, margin, y - 3, margin + tableWidth, y - 3);
                lineTopY = y;
            }

            DateTime? lastDay = null;
            foreach (var entry in entries)
            {
                var day = entry.Date!.Value.Date; // sempre valorizzato: BuildItineraryEntries scarta gli item senza alcuna data
                if (lastDay != day)
                {
                    lastDay = day;
                    currentGroupDay = day;
                    y = Math.Max(y, mapBottom); // il giorno precedente finisce sotto il suo schizzo
                    mapBottom = 0;
                    daySketch = DayMapSketch.Build(day,
                        entries.Where(e => e.Date!.Value.Date == day).ToList(), poiGroups, percorsi);
                    DrawGroupHeader(day, continued: false,
                        daySketch == null ? rowH : DayMapSketch.Height + 4);
                    if (daySketch != null)
                    {
                        daySketch.Draw(gfx!, margin + tableWidth - DayMapSketch.Width, y);
                        mapBottom = y + DayMapSketch.Height + 4;
                    }
                }

                // Margine di sicurezza a destra ridotto a 4pt (era 18, un
                // residuo di prima del rendering Markdown): con le tabelle
                // — bordate, quindi il limite destro è ben visibile — un
                // margine troppo largo si vedeva come spazio sprecato
                // rispetto al margine pagina, segnalato dall'utente.
                double descWidth = tableWidth - iconSize - timeColWidth - 8 - MapReserve();
                var descLines = MarkdownPdfRenderer.Layout(gfx!, entry.Description, descFont, descWidth);

                // L'etichetta va sempre a capo su più righe se non entra,
                // MAI troncata con l'ellissi (richiesta esplicita
                // dell'utente) — a differenza di prima (FitTextSingleLine),
                // che riduceva il font e poi tagliava. L'altezza della riga
                // cresce di conseguenza quando serve più di una riga.
                double iconX = margin + timeColWidth;
                double contentX = iconX + iconSize + 4;
                int? number = entry.IsRoute ? null : daySketch?.NumberAt(entry.Lat, entry.Lon);
                double badgeW = number.HasValue ? 2 * DayMapSketch.BadgeRadius + 3 : 0;
                string labelText = entry.IsStart switch
                {
                    true  => $"Inizio: {entry.Label}",
                    false => $"Fine: {entry.Label}",
                    null  => entry.Label
                };
                double labelWidth = margin + tableWidth - contentX - badgeW - 2 - MapReserve();
                var labelLines = WrapText(gfx!, labelText, labelFont, labelWidth);
                double entryRowH = Math.Max(rowH, labelLines.Count * descRowH);

                // Solo la riga stessa (ora/icona/etichetta) deve restare
                // intatta sulla stessa pagina — la descrizione, per quanto
                // lunga (un Markdown "cattivo" può superare abbondantemente
                // una pagina intera), scorre su tutte le pagine che
                // servono: paginata riga per riga più sotto, MAI un unico
                // controllo su tutta la sua altezza (che altrimenti fa
                // scattare un salto pagina anche subito dopo una pagina
                // fresca, e poi la disegna comunque tutta fuori bordo).
                if (y + entryRowH > h - margin)
                    PageBreak();

                string timeText = ItineraryOrdering.FormatTimeOnly(entry.Date.Value);
                gfx!.DrawString(timeText, dateFont, XBrushes.Black,
                    new XRect(margin, y, timeColWidth, entryRowH), XStringFormats.CenterLeft);

                double iconY = y + (entryRowH - iconSize * 0.85) / 2.0;
                gfx.DrawImage(GetIcon(entry.Icon), iconX, iconY, iconSize * 0.85, iconSize * 0.85);

                if (number.HasValue)
                    DayMapSketch.DrawBadge(gfx, contentX + DayMapSketch.BadgeRadius, y + entryRowH / 2,
                        number.Value, entry.Icon);

                double ly = y + (entryRowH - labelLines.Count * descRowH) / 2.0;
                foreach (var line in labelLines)
                {
                    gfx.DrawString(line, labelFont, XBrushes.Black,
                        new XRect(contentX + badgeW, ly, labelWidth, descRowH), XStringFormats.CenterLeft);
                    ly += descRowH;
                }
                y += entryRowH;

                foreach (var line in descLines)
                {
                    if (y + line.Height > h - margin)
                        PageBreak();
                    MarkdownPdfRenderer.DrawLine(gfx, line, iconX + iconSize + 4, y, XBrushes.Black,
                        (rect, url) => AddWebLinkFlipped(currentPage!, h, rect, url));
                    y += line.Height;
                }

                // Punti del percorso marcati POI, annidati sotto l'entry di
                // Inizio (o di Fine, se manca l'Inizio) — stesso layout di
                // DrawPercorsiListPages. Di norma non hanno una data propria,
                // TRANNE l'ultimo quando assorbe la data/ora di fine del
                // percorso (v. ItineraryOrdering.BuildItineraryEntries): in
                // quel caso mostra l'ora nella stessa colonna delle entry
                // di primo livello.
                if (entry.NestedPoints != null)
                {
                    double nestedX = iconX + iconSize + 12;
                    double npContentX = nestedX + nestedIconSize + 4;

                    // Le coordinate GPS non servono a niente in stampa (non
                    // sono azionabili su carta) — rimosse, richiesta
                    // esplicita dell'utente: la larghezza che occupavano va
                    // tutta all'etichetta, che ora va a capo su più righe
                    // invece di essere troncata con l'ellissi.
                    double npFullWidth = margin + tableWidth - npContentX - 2;

                    foreach (var np in entry.NestedPoints)
                    {
                        int? npNumber = daySketch?.NumberAt(np.Lat, np.Lon);
                        double npBadgeW = npNumber.HasValue ? 2 * DayMapSketch.BadgeRadius + 3 : 0;
                        double npLabelWidth = npFullWidth - MapReserve();
                        var npLabelLines = WrapText(gfx!, np.Label, nestedFont, npLabelWidth - npBadgeW);
                        var npDescLines = MarkdownPdfRenderer.Layout(gfx!, np.Description, nestedDescFont, npLabelWidth);
                        double npRowH = Math.Max(nestedRowH, npLabelLines.Count * nestedDescRowH);
                        if (y + npRowH > h - margin)
                            PageBreak();

                        if (np.Date.HasValue)
                        {
                            string npTimeText = ItineraryOrdering.FormatTimeOnly(np.Date.Value);
                            gfx!.DrawString(npTimeText, dateFont, XBrushes.Black,
                                new XRect(margin, y, timeColWidth, npRowH), XStringFormats.CenterLeft);
                        }

                        double npIconY = y + (npRowH - nestedIconSize * 0.85) / 2.0;
                        gfx!.DrawImage(GetIcon(np.Icon), nestedX, npIconY, nestedIconSize * 0.85, nestedIconSize * 0.85);

                        if (npNumber.HasValue)
                            DayMapSketch.DrawBadge(gfx!, npContentX + DayMapSketch.BadgeRadius, y + npRowH / 2,
                                npNumber.Value, np.Icon);

                        double nly = y + (npRowH - npLabelLines.Count * nestedDescRowH) / 2.0;
                        foreach (var line in npLabelLines)
                        {
                            gfx.DrawString(line, nestedFont, XBrushes.Black,
                                new XRect(npContentX + npBadgeW, nly, npLabelWidth - npBadgeW, nestedDescRowH), XStringFormats.CenterLeft);
                            nly += nestedDescRowH;
                        }
                        y += npRowH;

                        foreach (var line in npDescLines)
                        {
                            if (y + line.Height > h - margin)
                                PageBreak();
                            MarkdownPdfRenderer.DrawLine(gfx, line, npContentX, y, XBrushes.Black,
                                (rect, url) => AddWebLinkFlipped(currentPage!, h, rect, url));
                            y += line.Height;
                        }
                    }
                }
            }

            y = Math.Max(y, mapBottom);

            // Tratto finale della riga, per l'ultima pagina (le pagine
            // precedenti sono già state chiuse da PageBreak sopra).
            FlushColumnLine();

            return pageCount;
        }

        // Disegna l'elenco dei gruppi di POI (icona + nome + descrizione, poi
        // una riga per ogni POI con icona, etichetta e coordinate), in testa
        // al documento prima dell'indice. Crea automaticamente tutte le
        // pagine necessarie (nessun troncamento). Ritorna il numero di
        // pagine create. `itemFilter` (se presente) esclude i POI già
        // mostrati per intero nel "Piano di viaggio" — un gruppo che non ha
        // più nessun item dopo il filtro non compare affatto (niente
        // intestazione vuota).
        private int DrawPoiListPages(PdfDocument pdfDoc, List<PoiGroup> poiGroups,
            double pageWidthMm, double pageHeightMm, Func<PoiItem, bool>? itemFilter = null)
        {
            const double margin      = 24;
            const double groupRowH    = 20;
            const double itemRowH     = 16;
            const double iconSize     = 14;

            var titleFont    = new XFont("Arial", 16, XFontStyle.Bold);
            var groupFont    = new XFont("Arial", 11, XFontStyle.Bold);
            var descFont     = new XFont("Arial", 8);
            var itemFont     = new XFont("Arial", 9);
            var itemDescFont = new XFont("Arial", 6.5);
            var coordFont    = new XFont("Arial", 8);

            // Cache keyed su (icona, colore) invece che sul gruppo: l'icona
            // è ora una proprietà del singolo item, il colore resta del
            // gruppo — più item/gruppi diversi possono condividere la
            // stessa combinazione e riusare la stessa XImage.
            var iconCache = new Dictionary<PoiIconType, XImage>();
            XImage GetIcon(PoiIconType icon)
            {
                if (iconCache.TryGetValue(icon, out var cached)) return cached;
                using var bmp = PoiIconRenderer.RenderToBitmap(icon, 48);
                using var ms  = new MemoryStream();
                bmp.Encode(ms, SKEncodedImageFormat.Png, 100);
                ms.Position = 0;
                var xImg = XImage.FromStream(() => new MemoryStream(ms.ToArray()));
                iconCache[icon] = xImg;
                return xImg;
            }

            int pageCount = 0;
            XGraphics? gfx = null;
            PdfPage? currentPage = null;
            double w = 0, h = 0, tableWidth = 0, y = 0;

            void NewPage()
            {
                var page = pdfDoc.AddPage();
                currentPage = page;
                SetPageSize(page, pageWidthMm, pageHeightMm);
                gfx = XGraphics.FromPdfPage(page);
                w   = page.Width.Point;
                h   = page.Height.Point;
                gfx.DrawRectangle(XBrushes.White, 0, 0, w, h);
                tableWidth = w - 2 * margin;
                pageCount++;

                string title = pageCount == 1 ? "Punti di interesse" : "Punti di interesse - segue";
                gfx.DrawString(title, titleFont, XBrushes.Black,
                    new XRect(0, 18, w, 26), XStringFormats.TopCenter);

                y = 18 + 40;
            }

            NewPage();

            foreach (var group in poiGroups)
            {
                var items = itemFilter == null ? group.Items : group.Items.Where(itemFilter).ToList();
                if (items.Count == 0) continue;

                double groupDescWidth = tableWidth - iconSize - 12; // stesso margine di 4pt a destra, v. commento sopra in DrawItineraryPages
                var groupDescLines = MarkdownPdfRenderer.Layout(gfx!, group.Description, descFont, groupDescWidth);

                // Solo le RIGHE (intestazione gruppo + riga del primo POI)
                // devono stare sulla stessa pagina (mai un'intestazione
                // "orfana" col suo primo POI rimandato alla pagina dopo) —
                // le descrizioni, per quanto lunghe, scorrono su tutte le
                // pagine che servono, paginate riga per riga più sotto: MAI
                // un controllo su tutta la loro altezza, altrimenti un
                // Markdown più lungo di una pagina fa scattare un salto
                // pagina anche subito dopo una pagina fresca.
                double neededGroupStartH = groupRowH + itemRowH;
                if (y + neededGroupStartH > h - margin)
                    NewPage();

                gfx!.DrawRectangle(new XSolidBrush(XColor.FromArgb(230, 238, 250)), margin, y, tableWidth, groupRowH);
                // Il gruppo non ha più un'icona propria (icona = proprietà
                // del singolo POI): qui mostriamo solo lo swatch colore
                // condiviso da tutti i suoi POI, stesso schema di
                // DrawPercorsiListPages per i percorsi.
                var groupColor = PoiIconRenderer.ParseColor(group.ColorHex);
                var groupSwatchBrush = new XSolidBrush(XColor.FromArgb(groupColor.Alpha, groupColor.Red, groupColor.Green, groupColor.Blue));
                double groupSwatchY = y + (groupRowH - iconSize) / 2.0;
                gfx.DrawRectangle(groupSwatchBrush, margin + 3, groupSwatchY, iconSize, iconSize);
                gfx.DrawRectangle(XPens.DimGray, margin + 3, groupSwatchY, iconSize, iconSize);
                double groupNameWidth = tableWidth - iconSize - 16;
                var (groupNameFont, groupNameText) = FitTextSingleLine(gfx, group.Name, groupFont, groupNameWidth - 2, 7);
                gfx.DrawString(groupNameText, groupNameFont, XBrushes.Black,
                    new XRect(margin + iconSize + 8, y, groupNameWidth, groupRowH), XStringFormats.CenterLeft);
                y += groupRowH;

                foreach (var line in groupDescLines)
                {
                    if (y + line.Height > h - margin)
                        NewPage();
                    MarkdownPdfRenderer.DrawLine(gfx, line, margin + iconSize + 8, y, XBrushes.Black,
                        (rect, url) => AddWebLinkFlipped(currentPage!, h, rect, url));
                    y += line.Height;
                }

                foreach (var item in items)
                {
                    double descWidth = tableWidth - iconSize - 18;
                    var descLines = MarkdownPdfRenderer.Layout(gfx!, item.Description, itemDescFont, descWidth);
                    if (y + itemRowH > h - margin)
                        NewPage();

                    double iconY = y + (itemRowH - iconSize * 0.85) / 2.0;
                    gfx!.DrawImage(GetIcon(item.Icon ?? PoiIconType.Pin), margin + 10, iconY, iconSize * 0.85, iconSize * 0.85);
                    double itemLabelWidth = tableWidth * 0.55;
                    var (itemLabelFont, itemLabelText) = FitTextSingleLine(gfx, item.Label, itemFont, itemLabelWidth - 2, 6.5);
                    gfx.DrawString(itemLabelText, itemLabelFont, XBrushes.Black,
                        new XRect(margin + iconSize + 14, y, itemLabelWidth, itemRowH), XStringFormats.CenterLeft);
                    string coords = $"{item.Lon:F4}°E  {item.Lat:F4}°N";
                    gfx.DrawString(coords, coordFont, XBrushes.Black,
                        new XRect(margin + tableWidth * 0.62, y, tableWidth * 0.38 - 4, itemRowH), XStringFormats.CenterLeft);
                    y += itemRowH;

                    foreach (var line in descLines)
                    {
                        if (y + line.Height > h - margin)
                            NewPage();
                        MarkdownPdfRenderer.DrawLine(gfx, line, margin + iconSize + 14, y, XBrushes.Black,
                            (rect, url) => AddWebLinkFlipped(currentPage!, h, rect, url));
                        y += line.Height;
                    }
                }

                y += 6; // spazio tra gruppi
            }

            return pageCount;
        }

        // Formatta una singola data: solo il giorno se l'orario è mezzanotte
        // esatta ("nessun orario"), altrimenti data+ora — delega alla
        // versione condivisa con l'albero (ItineraryOrdering).
        private static string FormatSingleDate(DateTime d) => ItineraryOrdering.FormatSingleDate(d);

        // Formatta l'intervallo Da/A di un percorso per il titolo nell'elenco
        // percorsi: "" se nessuna data, la sola data se solo una delle due è
        // impostata (o sono uguali), altrimenti "Da - A" — delega alla stessa
        // versione condivisa usata dal Piano di viaggio.
        private static string FormatRouteDateRange(DateTime? start, DateTime? end) =>
            ItineraryOrdering.FormatDateRange(start, end, includeDayAbbrev: true);

        // Disegna l'elenco dei percorsi (swatch colore + nome + descrizione,
        // lunghezza e numero di punti), in testa al documento, dopo l'elenco
        // POI e prima dell'indice. Crea automaticamente tutte le pagine
        // necessarie (nessun troncamento). Ritorna il numero di pagine create.
        // `routeFilter` (se presente) esclude i percorsi già mostrati per
        // intero nel "Piano di viaggio".
        private int DrawPercorsiListPages(PdfDocument pdfDoc, List<Percorso> percorsi,
            double pageWidthMm, double pageHeightMm, Func<Percorso, bool>? routeFilter = null)
        {
            const double margin       = 24;
            const double rowH         = 20;
            const double swatchSz     = 12;
            const double poiItemRowH  = 16;
            const double poiIconSize  = 14;

            var titleFont    = new XFont("Arial", 16, XFontStyle.Bold);
            var nameFont     = new XFont("Arial", 10, XFontStyle.Bold);
            var descFont     = new XFont("Arial", 8);
            var metaFont     = new XFont("Arial", 8);
            var poiItemFont  = new XFont("Arial", 9);
            var poiDescFont  = new XFont("Arial", 6.5);
            var poiCoordFont = new XFont("Arial", 8);

            // Icone dei punti-POI dei percorsi: cache per (routeId, pointIndex)
            // dato che colore/icona possono differire punto per punto (icona
            // scelta dall'utente) pur condividendo sempre il colore del
            // percorso — stesso meccanismo di cache XImage di DrawPoiListPages.
            var poiIconCache = new Dictionary<string, XImage>();
            XImage GetRoutePoiIcon(Percorso route, GeoPoint point)
            {
                string key = $"{route.Id}_{point.PoiIcon}";
                if (poiIconCache.TryGetValue(key, out var cached)) return cached;
                using var bmp = PoiIconRenderer.RenderToBitmap(point.PoiIcon, 48);
                using var ms  = new MemoryStream();
                bmp.Encode(ms, SKEncodedImageFormat.Png, 100);
                ms.Position = 0;
                var xImg = XImage.FromStream(() => new MemoryStream(ms.ToArray()));
                poiIconCache[key] = xImg;
                return xImg;
            }

            int pageCount = 0;
            XGraphics? gfx = null;
            PdfPage? currentPage = null;
            double w = 0, h = 0, tableWidth = 0, y = 0;

            void NewPage()
            {
                var page = pdfDoc.AddPage();
                currentPage = page;
                SetPageSize(page, pageWidthMm, pageHeightMm);
                gfx = XGraphics.FromPdfPage(page);
                w   = page.Width.Point;
                h   = page.Height.Point;
                gfx.DrawRectangle(XBrushes.White, 0, 0, w, h);
                tableWidth = w - 2 * margin;
                pageCount++;

                string title = pageCount == 1 ? "Percorsi" : "Percorsi - segue";
                gfx.DrawString(title, titleFont, XBrushes.Black,
                    new XRect(0, 18, w, 26), XStringFormats.TopCenter);

                y = 18 + 40;
            }

            NewPage();

            foreach (var r in percorsi)
            {
                if (routeFilter != null && !routeFilter(r)) continue;

                double descWidth = tableWidth - swatchSz - 18;
                var descLines = MarkdownPdfRenderer.Layout(gfx!, r.Description, descFont, descWidth);
                // Solo la riga stessa deve restare intatta — la descrizione
                // scorre su più pagine se serve, paginata riga per riga.
                if (y + rowH > h - margin)
                    NewPage();

                gfx!.DrawRectangle(new XSolidBrush(XColor.FromArgb(230, 238, 250)), margin, y, tableWidth, rowH);

                var color = PercorsoRenderer.ParseColor(r.ColorHex);
                var swatchBrush = new XSolidBrush(XColor.FromArgb(color.Alpha, color.Red, color.Green, color.Blue));
                double swatchY = y + (rowH - swatchSz) / 2.0;
                gfx.DrawRectangle(swatchBrush, margin + 6, swatchY, swatchSz, swatchSz);
                gfx.DrawRectangle(XPens.DimGray, margin + 6, swatchY, swatchSz, swatchSz);

                // Se il percorso ha una data (Da e/o A), va prima del nome —
                // stessa convenzione già usata nell'albero di navigazione
                // (MainWindow.FormatItineraryDate) per POI/percorsi datati.
                string routeTitle = FormatRouteDateRange(r.StartDateTime, r.EndDateTime) is { Length: > 0 } dateRange
                    ? $"{dateRange}  {r.Label}" : r.Label;
                double routeTitleWidth = tableWidth * 0.55 - swatchSz - 14;
                var (routeTitleFont, routeTitleText) = FitTextSingleLine(gfx, routeTitle, nameFont, routeTitleWidth - 2, 7);
                gfx.DrawString(routeTitleText, routeTitleFont, XBrushes.Black,
                    new XRect(margin + swatchSz + 14, y, routeTitleWidth, rowH), XStringFormats.CenterLeft);

                double lengthKm = PercorsoRenderer.LengthKm(r);
                string meta = $"{lengthKm:0.##} km  ·  {r.Points.Count} punti";
                gfx.DrawString(meta, metaFont, XBrushes.Black,
                    new XRect(margin + tableWidth * 0.62, y, tableWidth * 0.38 - 6, rowH), XStringFormats.CenterLeft);

                y += rowH;

                foreach (var line in descLines)
                {
                    if (y + line.Height > h - margin)
                        NewPage();
                    MarkdownPdfRenderer.DrawLine(gfx, line, margin + swatchSz + 14, y, XBrushes.Black,
                        (rect, url) => AddWebLinkFlipped(currentPage!, h, rect, url));
                    y += line.Height;
                }

                // Punti del percorso marcati come POI: elencati annidati sotto
                // il percorso stesso (non nella pagina POI separata, restano
                // "dentro la definizione del percorso" come richiesto) — stesso
                // layout icona/etichetta/coordinate/descrizione di DrawPoiListPages.
                var firstRoutePoint = r.Points[0];
                for (int pi = 0; pi < r.Points.Count; pi++)
                {
                    var point = r.Points[pi];
                    if (!point.IsPoi) continue;

                    // Percorso ad anello (ultimo punto coincidente col primo,
                    // stesso POI): la descrizione è già stata stampata alla
                    // riga del primo punto, non ripeterla identica alla fine.
                    bool isClosingLoopDuplicate = pi == r.Points.Count - 1 && pi > 0
                        && firstRoutePoint.IsPoi
                        && Math.Abs(point.Lon - firstRoutePoint.Lon) < 1e-7
                        && Math.Abs(point.Lat - firstRoutePoint.Lat) < 1e-7
                        && string.Equals(point.PoiDescription, firstRoutePoint.PoiDescription, StringComparison.Ordinal);

                    // Mancava la sottrazione di swatchSz (lo spessore dello
                    // swatch colore a inizio riga, incluso nell'offset X di
                    // disegno più sotto): il testo poteva sconfinare di
                    // swatchSz oltre il margine destro pagina — bug trovato
                    // sistemando il margine (v. DrawItineraryPages sopra).
                    double pointDescWidth = tableWidth - swatchSz - poiIconSize - 24;
                    var pointDescLines = isClosingLoopDuplicate
                        ? new List<MarkdownPdfLine>()
                        : MarkdownPdfRenderer.Layout(gfx!, point.PoiDescription, poiDescFont, pointDescWidth);
                    if (y + poiItemRowH > h - margin)
                        NewPage();

                    double iconY = y + (poiItemRowH - poiIconSize * 0.85) / 2.0;
                    gfx!.DrawImage(GetRoutePoiIcon(r, point), margin + swatchSz + 16, iconY, poiIconSize * 0.85, poiIconSize * 0.85);
                    double pointLabelWidth = tableWidth * 0.55;
                    var (pointLabelFont, pointLabelText) = FitTextSingleLine(gfx, point.PoiLabel, poiItemFont, pointLabelWidth - 2, 6.5);
                    gfx.DrawString(pointLabelText, pointLabelFont, XBrushes.Black,
                        new XRect(margin + swatchSz + poiIconSize + 20, y, pointLabelWidth, poiItemRowH), XStringFormats.CenterLeft);
                    string pointCoords = $"{point.Lon:F4}°E  {point.Lat:F4}°N";
                    gfx.DrawString(pointCoords, poiCoordFont, XBrushes.Black,
                        new XRect(margin + tableWidth * 0.62, y, tableWidth * 0.38 - 4, poiItemRowH), XStringFormats.CenterLeft);
                    y += poiItemRowH;

                    foreach (var line in pointDescLines)
                    {
                        if (y + line.Height > h - margin)
                            NewPage();
                        MarkdownPdfRenderer.DrawLine(gfx, line, margin + swatchSz + poiIconSize + 20, y, XBrushes.Black,
                            (rect, url) => AddWebLinkFlipped(currentPage!, h, rect, url));
                        y += line.Height;
                    }
                }

                y += 4; // spazio tra percorsi
            }

            return pageCount;
        }

        // Struttura per le pagine adiacenti
        private record AdjacentPages(
            MapPage? North, MapPage? South, MapPage? East, MapPage? West);

        // Trova le pagine adiacenti (che si sovrappongono sui bordi)
        private AdjacentPages FindAdjacentPages(MapPage page, List<MapPage> all)
        {
            MapPage? north = null, south = null, east = null, west = null;

            foreach (var other in all)
            {
                if (other.Id == page.Id) continue;

                // Controlla sovrapposizione in longitudine (stessa fascia orizzontale)
                bool overlapLon = other.GeoBounds.MinLon < page.GeoBounds.MaxLon &&
                                  other.GeoBounds.MaxLon > page.GeoBounds.MinLon;
                // Controlla sovrapposizione in latitudine
                bool overlapLat = other.GeoBounds.MinLat < page.GeoBounds.MaxLat &&
                                  other.GeoBounds.MaxLat > page.GeoBounds.MinLat;

                if (overlapLon)
                {
                    // Pagina a nord: il suo minLat è vicino al mio maxLat
                    if (other.GeoBounds.MinLat >= page.GeoBounds.MaxLat - 0.01 && north == null)
                        north = other;
                    // Pagina a sud
                    if (other.GeoBounds.MaxLat <= page.GeoBounds.MinLat + 0.01 && south == null)
                        south = other;
                }
                if (overlapLat)
                {
                    // Pagina a est
                    if (other.GeoBounds.MinLon >= page.GeoBounds.MaxLon - 0.001 && east == null)
                        east = other;
                    // Pagina a ovest
                    if (other.GeoBounds.MaxLon <= page.GeoBounds.MinLon + 0.001 && west == null)
                        west = other;
                }
            }

            return new AdjacentPages(north, south, east, west);
        }

        // ---------------------------------------------------------------
        // MAPPA RIASSUNTIVA
        // ---------------------------------------------------------------

        // Calcola il GeoRect che racchiude pagine, POI e percorsi (con un
        // margine del 10%) — la mappa riassuntiva deve includere anche
        // POI/percorsi nel suo inquadramento, non solo le pagine mappa,
        // richiesta esplicita dell'utente: prima un POI/percorso fuori
        // dall'area coperta dalle pagine restava fuori campo nella mappa
        // riassuntiva anche se compariva nel gazetteer. Serve anche per il
        // caso "0 pagine ma POI/percorsi presenti" (v. GenerateAsync): senza
        // pagine, i confini derivano interamente da POI/percorsi. Ritorna
        // null solo se non c'è proprio nulla da inquadrare (pagine, POI e
        // percorsi tutti vuoti).
        private static GeoRect? CalcOverallBounds(List<MapPage> pages, List<PoiGroup> poiGroups, List<Percorso> percorsi)
        {
            var lons = new List<double>();
            var lats = new List<double>();

            foreach (var p in pages)
            {
                lons.Add(p.GeoBounds.MinLon); lons.Add(p.GeoBounds.MaxLon);
                lats.Add(p.GeoBounds.MinLat); lats.Add(p.GeoBounds.MaxLat);
            }
            foreach (var g in poiGroups)
                foreach (var item in g.Items)
                {
                    lons.Add(item.Lon);
                    lats.Add(item.Lat);
                }
            foreach (var r in percorsi)
                foreach (var pt in r.Points)
                {
                    lons.Add(pt.Lon);
                    lats.Add(pt.Lat);
                }

            if (lons.Count == 0) return null;

            double minLon = lons.Min(), maxLon = lons.Max();
            double minLat = lats.Min(), maxLat = lats.Max();

            // Padding 10% su ogni lato; con un solo punto (span zero, es. un
            // singolo POI senza pagine/percorsi) un padding proporzionale
            // resterebbe zero — margine minimo fisso (~1km) per evitare un
            // rettangolo degenere che manderebbe in errore il calcolo dello zoom.
            double padLon = Math.Max((maxLon - minLon) * 0.10, 0.01);
            double padLat = Math.Max((maxLat - minLat) * 0.10, 0.01);

            return new GeoRect
            {
                MinLon = minLon - padLon,
                MaxLon = maxLon + padLon,
                MinLat = minLat - padLat,
                MaxLat = maxLat + padLat
            };
        }

        // Scarica i tile per la mappa riassuntiva al livello di zoom corretto
        // per far vedere l'intero insieme di pagine/POI/percorsi in una sola immagine.
        private async Task<SKBitmap?> RenderOverviewAsync(List<MapPage> pages, List<PoiGroup> poiGroups, List<Percorso> percorsi, StradarioSettings settings)
        {
            var (pageWidthMm, pageHeightMm) = settings.GetPageDimensionsMm();
            double mapWidthMm  = pageWidthMm  - 2 * BorderMarginMm;
            double mapHeightMm = pageHeightMm - 2 * BorderMarginMm;

            int pixW = (int)(mapWidthMm  / 25.4 * settings.Dpi);
            int pixH = (int)(mapHeightMm / 25.4 * settings.Dpi);

            // Nessun dato affatto (0 pagine, 0 POI, 0 percorsi): nessun
            // inquadramento possibile, niente da scaricare.
            if (CalcOverallBounds(pages, poiGroups, percorsi) is not { } bounds)
                return null;

            double centerLon = bounds.CenterLon;
            double centerLat = bounds.CenterLat;
            double cosLat    = Math.Cos(centerLat * Math.PI / 180.0);

            // Estensione in gradi che deve entrare nel canvas
            double lonExtent = bounds.Width;
            double latExtent = bounds.Height;

            // Quanti pixel occupa un grado di longitudine: pixPerDegLon = 256 * 2^z / 360
            // Quanti pixel occupa un grado di latitudine (Mercatore):
            //   pixPerDegLat ≈ pixPerDegLon * cos(lat)  →  gradi lat "pesano" meno pixel
            // Quindi per coprire latExtent gradi in pixH pixel:
            //   pixH = latExtent * pixPerDegLon * cosLat  →  zLat = log2(pixH*360/(256*latExtent*cosLat))
            double zLon = Math.Log2(pixW * 360.0 / (256.0 * lonExtent));
            double zLat = Math.Log2(pixH * 360.0 / (256.0 * latExtent * cosLat));

            int zoom = Math.Clamp((int)Math.Floor(Math.Min(zLon, zLat)), 1, 15);

            var bitmap = await RenderTilesAsync(centerLon, centerLat, zoom, pixW, pixH,
                settings.GetEffectiveTileServerUrl());

            bitmap = ApplyContrastPipeline(bitmap, settings);

            return bitmap;
        }

        // Applica in sequenza le tre trasformazioni raster opzionali
        // (PdfContrastMode, rinforzo contorni, retinatura B/N) nello stesso
        // ordine verificato su tile reali in Services/MapContrastFilter.cs:
        // modalità di contrasto → contorni → retinatura (solo se la
        // modalità è BlackWhite). Condiviso dai due punti che compongono il
        // raster di sfondo (pagina mappa e overview), così restano sempre
        // sincronizzati.
        private static SKBitmap? ApplyContrastPipeline(SKBitmap? bitmap, StradarioSettings settings)
        {
            if (bitmap == null) return null;

            if (settings.PdfContrastMode != PdfContrastMode.None)
                bitmap = MapContrastFilter.Apply(bitmap, settings.PdfContrastMode);

            if (settings.PdfEdgeReinforcement)
                bitmap = MapContrastFilter.ApplyEdgeReinforcement(bitmap);

            if (settings.PdfContrastMode == PdfContrastMode.BlackWhite && settings.PdfDitherBlackWhite)
                bitmap = MapContrastFilter.ApplyFloydSteinbergDither(bitmap);

            return bitmap;
        }

        // Disegna la pagina PDF riassuntiva: mappa + rettangoli + etichette.
        // La conversione geo→pixel PDF usa la stessa proiezione WebMercator
        // usata da RenderTilesAsync, così i rettangoli si sovrappongono correttamente.
        private void DrawOverviewPage(PdfPage pdfPage, SKBitmap? mapBitmap,
            List<MapPage> pages, List<PoiGroup> poiGroups, List<Percorso> percorsi, string projectName, StradarioSettings settings)
        {
            using var gfx = XGraphics.FromPdfPage(pdfPage);
            double w = pdfPage.Width.Point;
            double h = pdfPage.Height.Point;

            double marginPt = BorderMarginMm * 2.8346;
            double mapX = marginPt;
            double mapY = marginPt + 28; // spazio per il titolo
            double mapW = w - 2 * marginPt;
            double mapH = h - 2 * marginPt - 28;

            // Titolo
            var titleFont = new XFont("Arial", 13, XFontStyle.Bold);
            gfx.DrawString($"{projectName}  –  Mappa riassuntiva",
                titleFont, XBrushes.Black,
                new XRect(mapX, marginPt, mapW, 24), XStringFormats.CenterLeft);

            // Mappa di sfondo
            if (mapBitmap != null)
            {
                using var ms = new MemoryStream();
                mapBitmap.Encode(ms, SKEncodedImageFormat.Png, 90);
                ms.Position = 0;
                var xImg = XImage.FromStream(() => new MemoryStream(ms.ToArray()));
                gfx.DrawImage(xImg, mapX, mapY, mapW, mapH);
            }
            else
            {
                gfx.DrawRectangle(XBrushes.LightGray, mapX, mapY, mapW, mapH);
            }
            gfx.DrawRectangle(XPens.Black, mapX, mapY, mapW, mapH);

            // Ricalcola zoom e centro identici a RenderOverviewAsync
            var (pageWidthMm, pageHeightMm) = settings.GetPageDimensionsMm();
            double mapWidthMm  = pageWidthMm  - 2 * BorderMarginMm;
            double mapHeightMm = pageHeightMm - 2 * BorderMarginMm;
            int pixW = (int)(mapWidthMm  / 25.4 * settings.Dpi);
            int pixH = (int)(mapHeightMm / 25.4 * settings.Dpi);

            // Nessun dato affatto: niente rettangoli/percorsi da disegnare
            // sopra il placeholder grigio già tracciato sopra.
            if (CalcOverallBounds(pages, poiGroups, percorsi) is not { } bounds)
                return;

            double centerLon = bounds.CenterLon;
            double centerLat = bounds.CenterLat;
            double cosLat    = Math.Cos(centerLat * Math.PI / 180.0);

            double zLon = Math.Log2(pixW * 360.0 / (256.0 * bounds.Width));
            double zLat = Math.Log2(pixH * 360.0 / (256.0 * bounds.Height * cosLat));
            int zoom = Math.Clamp((int)Math.Floor(Math.Min(zLon, zLat)), 1, 15);

            // Conversione geo → pixel canvas (stesso sistema di RenderTilesAsync)
            // poi scala da pixel canvas a punti PDF
            double scaleX = mapW / pixW;
            double scaleY = mapH / pixH;

            double centerTileX = GeoUtils.LonToTileX(centerLon, zoom);
            double centerTileY = GeoUtils.LatToTileY(centerLat, zoom);

            (double px, double py) GeoToPdf(double lon, double lat)
            {
                double tileX   = GeoUtils.LonToTileX(lon, zoom);
                double tileY   = GeoUtils.LatToTileY(lat, zoom);
                double canvasX = (tileX - centerTileX) * 256.0 + pixW / 2.0;
                double canvasY = (tileY - centerTileY) * 256.0 + pixH / 2.0;
                return (mapX + canvasX * scaleX, mapY + canvasY * scaleY);
            }

            // Stili
            var rectPen     = new XPen(XColor.FromArgb(30, 100, 220), 1.2);
            var fillBrush   = new XSolidBrush(XColor.FromArgb(50, 30, 120, 220));
            var labelFont   = new XFont("Arial", 7, XFontStyle.Bold);
            var numFont     = new XFont("Arial", 6);
            var shadowBrush = new XSolidBrush(XColor.FromArgb(255, 255, 255, 255));

            // XGraphics/PdfSharpCore non ha uno stroke di testo nativo (a
            // differenza di SkiaSharp, vedi PoiIconRenderer.DrawHaloText):
            // simula un vero alone bianco disegnando il testo 8 volte,
            // spostato di ±1pt in ogni direzione, PRIMA del testo nero finale
            // — non una singola ombra sfalsata come in una versione
            // precedente (illeggibile sul lato del glifo opposto all'ombra,
            // segnalato dall'utente su una mappa OSM densa).
            void DrawHaloString(string s, XFont font, XRect rect, XStringFormat format)
            {
                foreach (var (dx, dy) in HaloOffsets)
                    gfx.DrawString(s, font, shadowBrush, new XRect(rect.X + dx, rect.Y + dy, rect.Width, rect.Height), format);
                gfx.DrawString(s, font, XBrushes.Black, rect, format);
            }

            foreach (var page in pages)
            {
                var (x1, y1) = GeoToPdf(page.GeoBounds.MinLon, page.GeoBounds.MaxLat);
                var (x2, y2) = GeoToPdf(page.GeoBounds.MaxLon, page.GeoBounds.MinLat);

                // Clamp ai bordi della mappa visibile
                x1 = Math.Max(x1, mapX); y1 = Math.Max(y1, mapY);
                x2 = Math.Min(x2, mapX + mapW); y2 = Math.Min(y2, mapY + mapH);

                double rw = x2 - x1;
                double rh = y2 - y1;
                if (rw <= 0 || rh <= 0) continue;

                gfx.DrawRectangle(fillBrush, x1, y1, rw, rh);
                gfx.DrawRectangle(rectPen,   x1, y1, rw, rh);

                // Label centrata con alone — rimpicciolita/troncata per
                // entrare nel rettangolo pagina (spesso piccolo sulla mappa
                // riassuntiva): a font fisso un'etichetta lunga usciva dal
                // rettangolo senza alcun adattamento.
                if (rw > 10 && rh > 8)
                {
                    var labelRect = new XRect(x1 + 1, y1 + 1, rw - 2, rh - 2);
                    var (pageLabelFont, pageLabelText) = FitTextSingleLine(gfx, page.Label, labelFont, rw - 2, 4.5);
                    DrawHaloString(pageLabelText, pageLabelFont, labelRect, XStringFormats.Center);
                }

                // Numero di pagina in basso a destra (se il rettangolo è abbastanza grande)
                if (rw > 22 && rh > 14)
                    gfx.DrawString($"p.{page.PageNumber}", numFont, XBrushes.Black,
                        new XRect(x1 + 1, y2 - 10, rw - 2, 9), XStringFormats.BottomRight);
            }

            // Percorsi/POI: disegnati in QUATTRO fasi separate e GLOBALI (su
            // tutti i percorsi/POI insieme, non un percorso per volta): 1)
            // tutte le linee, 2) decisioni di decluttering (nessun disegno),
            // 3) tutte le icone, 4) tutte le etichette — stesso schema e
            // stessa motivazione delle pagine mappa (SkiaSharp), vedi
            // RenderMapPageAsync: prima le fasi erano interlacciate per
            // percorso e la linea di un percorso disegnato DOPO finiva sopra
            // l'etichetta di un percorso disegnato prima, illeggibile — bug
            // reale segnalato dall'utente ("ho delle etichette SOTTO a delle
            // linee").
            var routeLabelFont = new XFont("Arial", 6.5, XFontStyle.Bold);

            // --- FASE 1: LINEE (tutti i percorsi) -----------------------------
            var routePens = new Dictionary<Percorso, XPen>();
            var routePtsPdf = new Dictionary<Percorso, List<(double px, double py)>>();
            foreach (var route in percorsi)
            {
                if (route.Points.Count == 0) continue;
                var color = settings.PdfContrastMode == PdfContrastMode.BlackWhite
                    ? SKColors.Black : PercorsoRenderer.ParseColor(route.ColorHex);
                var pen = new XPen(XColor.FromArgb(color.Alpha, color.Red, color.Green, color.Blue), 1.6);
                var ptsPdf = route.Points.Select(p => GeoToPdf(p.Lon, p.Lat)).ToList();
                routePens[route] = pen;
                routePtsPdf[route] = ptsPdf;

                if (ptsPdf.Count >= 2)
                    for (int i = 1; i < ptsPdf.Count; i++)
                        gfx.DrawLine(pen, ptsPdf[i - 1].px, ptsPdf[i - 1].py, ptsPdf[i].px, ptsPdf[i].py);
            }

            // Segmenti di tutte le linee appena disegnate — usati in fase 2
            // per preferire posizioni-etichetta che non le attraversano ("se
            // possibile", richiesta esplicita dell'utente).
            var lineSegments = new List<(double x1, double y1, double x2, double y2)>();
            foreach (var ptsPdf in routePtsPdf.Values)
                for (int i = 1; i < ptsPdf.Count; i++)
                    lineSegments.Add((ptsPdf[i - 1].px, ptsPdf[i - 1].py, ptsPdf[i].px, ptsPdf[i].py));

            // --- FASE 2: DECISIONI ETICHETTE (nessun disegno) -----------------
            // Decluttering automatico (stessa logica delle pagine mappa, vedi
            // PoiIconRenderer.TryPlaceLabel, qui riscritta per XGraphics
            // invece di SkiaSharp — la mappa riassuntiva condensa l'intero
            // progetto in un'unica immagine piccola, dove le sovrapposizioni
            // sono ancora più probabili che nelle singole pagine). Priorità:
            // i POI di gruppo riservano il loro spazio PRIMA di processare
            // percorsi/punti-POI inline, quindi vincono in caso di
            // sovrapposizione.
            var occupiedRects = new List<XRect>();

            // Rettangolo di riserva dimensionato sulla larghezza REALE del
            // testo (dopo FitTextSingleLine), non su una larghezza fissa di
            // 80pt per ogni etichetta indipendentemente dalla sua lunghezza.
            // BUG REALE trovato dall'utente su un progetto vero (Cina.stradario,
            // 13 POI singoli + 117 POI inline su 37 percorsi, 0 pagine mappa —
            // tutto deve stare sull'unica riassuntiva a scala nazionale): 80pt
            // su una pagina che copre l'intera Cina equivalgono a diversi gradi
            // di longitudine, quindi anche etichette cortissime ("K W") si
            // "mangiavano" uno spazio enorme, esaurendo quasi subito i posti
            // disponibili — quasi solo le (poche) etichette dei gruppi POI,
            // valutate per prime, riuscivano a entrare, schiacciando quasi
            // tutte le 117 dei percorsi anche quando geograficamente distanti.
            //
            // TryPlaceLabel prova PIÙ posizioni candidate attorno al punto
            // (destra, sinistra, sopra, sotto — in quest'ordine di preferenza
            // estetica) invece di arrendersi subito se la sola posizione a
            // destra è occupata: "meglio un'etichetta spostata che nessuna",
            // richiesta esplicita dell'utente dopo aver visto troppe etichette
            // sparire su un progetto molto denso. Fra le posizioni libere da
            // altre etichette, preferisce quella che non attraversa una linea
            // di percorso, se ce n'è una. Ritorna null se nessuna delle 4
            // posizioni è libera dalle altre etichette.
            (XFont Font, string Text, XRect Rect)? TryPlaceLabel(double px, double py, string label)
            {
                if (string.IsNullOrWhiteSpace(label)) return null;
                var (font, text) = FitTextSingleLine(gfx, label, routeLabelFont, 78, 5.5);
                double textW = gfx.MeasureString(text, font).Width;
                double cw = textW + 4, ch = 9;
                var candidates = new[]
                {
                    new XRect(px + 3,           py - 8,      cw, ch), // destra
                    new XRect(px - cw - 3,      py - 8,      cw, ch), // sinistra
                    new XRect(px - cw / 2,      py - ch - 5, cw, ch), // sopra, centrata
                    new XRect(px - cw / 2,      py + 5,      cw, ch), // sotto, centrata
                };

                (XFont, string, XRect)? firstFreeOfLabels = null;
                foreach (var rect in candidates)
                {
                    bool overlapsLabel = false;
                    foreach (var r in occupiedRects)
                        if (r.IntersectsWith(rect)) { overlapsLabel = true; break; }
                    if (overlapsLabel) continue;

                    firstFreeOfLabels ??= (font, text, rect);

                    bool overlapsLine = false;
                    foreach (var l in lineSegments)
                        if (SegmentIntersectsRect(l.x1, l.y1, l.x2, l.y2, rect)) { overlapsLine = true; break; }

                    if (!overlapsLine)
                    {
                        occupiedRects.Add(rect);
                        return (font, text, rect);
                    }
                }
                if (firstFreeOfLabels is { } f)
                {
                    occupiedRects.Add(f.Item3);
                    return f;
                }
                return null;
            }

            // Quando più POI (di gruppo o inline su percorsi diversi)
            // coincidono nello stesso punto con la stessa etichetta
            // testuale, va stampata una sola volta — l'icona di ciascuno
            // resta comunque disegnata in fase 3 (v. GeoUtils.LabelDedupKey).
            var seenLabelKeys = new HashSet<(string Label, long LonKey, long LatKey)>();

            var groupLabelPlacement = new Dictionary<PoiItem, (XFont Font, string Text, XRect Rect)?>();
            foreach (var pg in poiGroups)
                foreach (var pi in pg.Items)
                {
                    var (ppx, ppy) = GeoToPdf(pi.Lon, pi.Lat);
                    bool isDuplicateLabel = !string.IsNullOrWhiteSpace(pi.Label)
                        && !seenLabelKeys.Add((pi.Label, GeoUtils.LabelDedupKey(pi.Lon), GeoUtils.LabelDedupKey(pi.Lat)));
                    groupLabelPlacement[pi] = isDuplicateLabel ? null : TryPlaceLabel(ppx, ppy, pi.Label);
                }

            var routeLabelPlacement  = new Dictionary<Percorso, (XFont Font, string Text, XRect Rect)?>();
            var inlinePoiPlacement   = new Dictionary<GeoPoint, (XFont Font, string Text, XRect Rect)?>();
            foreach (var route in percorsi)
            {
                if (!routePtsPdf.TryGetValue(route, out var ptsPdf)) continue;

                bool hasInlinePoi = route.Points.Any(p => p.IsPoi);
                if (!hasInlinePoi && !string.IsNullOrWhiteSpace(route.Label))
                {
                    // Ancora nel baricentro (pesato per lunghezza segmento)
                    // invece del primo punto — v. GeoUtils.PolylineCentroid.
                    var (centroidLon, centroidLat) = GeoUtils.PolylineCentroid(route.Points);
                    var (ccx, ccy) = GeoToPdf(centroidLon, centroidLat);
                    routeLabelPlacement[route] = TryPlaceLabel(ccx, ccy, route.Label);
                }

                for (int i = 0; i < route.Points.Count; i++)
                {
                    var gp = route.Points[i];
                    if (!gp.IsPoi) continue;
                    bool isDuplicateLabel = !string.IsNullOrWhiteSpace(gp.PoiLabel)
                        && !seenLabelKeys.Add((gp.PoiLabel, GeoUtils.LabelDedupKey(gp.Lon), GeoUtils.LabelDedupKey(gp.Lat)));
                    inlinePoiPlacement[gp] = isDuplicateLabel ? null : TryPlaceLabel(ptsPdf[i].px, ptsPdf[i].py, gp.PoiLabel);
                }
            }

            // --- FASE 3: ICONE (tutti i percorsi, poi tutti i POI di gruppo) -
            foreach (var route in percorsi)
            {
                if (!routePtsPdf.TryGetValue(route, out var ptsPdf)) continue;
                var color = settings.PdfContrastMode == PdfContrastMode.BlackWhite
                    ? SKColors.Black : PercorsoRenderer.ParseColor(route.ColorHex);
                var poiBrush = new XSolidBrush(XColor.FromArgb(color.Alpha, color.Red, color.Green, color.Blue));
                for (int i = 0; i < route.Points.Count; i++)
                {
                    if (!route.Points[i].IsPoi) continue;
                    var (px, py) = ptsPdf[i];
                    gfx.DrawEllipse(poiBrush, px - 2.2, py - 2.2, 4.4, 4.4);
                    gfx.DrawEllipse(XPens.White, px - 2.2, py - 2.2, 4.4, 4.4);
                }
            }

            // POI "liberi" (gruppi standalone, non i punti-POI inline dei
            // percorsi già disegnati sopra) — prima erano inclusi solo
            // nell'inquadramento (v. CalcOverallBounds) ma non disegnati:
            // richiesta esplicita dell'utente. Stesso stile minimale
            // (cerchietto pieno + etichetta) essendo la riassuntiva
            // puramente vettoriale, nessun PoiIconRenderer/bitmap qui.
            foreach (var group in poiGroups)
            {
                var color = settings.PdfContrastMode == PdfContrastMode.BlackWhite
                    ? SKColors.Black : PoiIconRenderer.ParseColor(group.ColorHex);
                var poiBrush = new XSolidBrush(XColor.FromArgb(color.Alpha, color.Red, color.Green, color.Blue));
                foreach (var item in group.Items)
                {
                    var (px, py) = GeoToPdf(item.Lon, item.Lat);
                    gfx.DrawEllipse(poiBrush, px - 2.5, py - 2.5, 5, 5);
                    gfx.DrawEllipse(XPens.White, px - 2.5, py - 2.5, 5, 5);
                }
            }

            // --- FASE 4: ETICHETTE (tutte, usando le posizioni di fase 2) ----
            foreach (var route in percorsi)
            {
                if (routeLabelPlacement.TryGetValue(route, out var rp) && rp is { } r)
                    DrawHaloString(r.Text, r.Font, r.Rect, XStringFormats.TopLeft);
                foreach (var gp in route.Points)
                {
                    if (!gp.IsPoi) continue;
                    if (inlinePoiPlacement.TryGetValue(gp, out var ip) && ip is { } p)
                        DrawHaloString(p.Text, p.Font, p.Rect, XStringFormats.TopLeft);
                }
            }

            foreach (var group in poiGroups)
                foreach (var item in group.Items)
                    if (groupLabelPlacement.TryGetValue(item, out var gp2) && gp2 is { } p2)
                        DrawHaloString(p2.Text, p2.Font, p2.Rect, XStringFormats.TopLeft);
        }

        // ---------------------------------------------------------------
        // Metodo generico di download tile: scarica una zona di mappa
        // centrata su (centerLon, centerLat) al livello zoom dato.
        // ---------------------------------------------------------------
        private async Task<SKBitmap?> RenderTilesAsync(
            double centerLon, double centerLat, int zoom, int pixW, int pixH,
            string tileServerUrl, double tileSizePx = 256.0)
        {
            var bitmap  = new SKBitmap(pixW, pixH);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor(220, 220, 220));

            // Dimensione a cui disegnare ogni tile (256 nativi = scala non corretta;
            // valore frazionario = scala cartografica esatta, vedi CalcScaleExactTiling).
            double tileSize = tileSizePx;
            double cx = GeoUtils.LonToTileX(centerLon, zoom);
            double cy = GeoUtils.LatToTileY(centerLat, zoom);

            int tilesX  = (int)Math.Ceiling(pixW / tileSize) + 2;
            int tilesY  = (int)Math.Ceiling(pixH / tileSize) + 2;
            int startX  = (int)Math.Floor(cx - tilesX / 2.0);
            int startY  = (int)Math.Floor(cy - tilesY / 2.0);
            int maxTile = (int)Math.Pow(2, zoom);

            var tileJobs = new List<(int tx, int ty, int wrapped, float px, float py)>();
            for (int tx = startX; tx <= startX + tilesX; tx++)
            {
                for (int ty = startY; ty <= startY + tilesY; ty++)
                {
                    if (ty < 0 || ty >= maxTile) continue;
                    int   wrapped = ((tx % maxTile) + maxTile) % maxTile;
                    float px      = (float)((tx - cx) * tileSize + pixW / 2.0);
                    float py      = (float)((ty - cy) * tileSize + pixH / 2.0);
                    tileJobs.Add((tx, ty, wrapped, px, py));
                }
            }

            var semaphore = new SemaphoreSlim(4, 4);
            var results   = new ConcurrentDictionary<(int, int), (SKBitmap bmp, float px, float py)>();

            var tasks = tileJobs.Select(async job =>
            {
                await semaphore.WaitAsync();
                try
                {
                    // Sostituisce {z}/{x}/{y} nel template URL
                    string url = tileServerUrl
                        .Replace("{z}", zoom.ToString())
                        .Replace("{x}", job.wrapped.ToString())
                        .Replace("{y}", job.ty.ToString());

                    using var cts  = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    byte[]    data = await _http.GetByteArrayAsync(url, cts.Token);
                    var       bmp  = SKBitmap.Decode(data);
                    if (bmp != null)
                        results[(job.tx, job.ty)] = (bmp, job.px, job.py);
                }
                catch { }
                finally { semaphore.Release(); }
            });

            await Task.WhenAll(tasks);

            // Interpolazione di qualità perché i tile a 256px vengono ridimensionati
            // a tileSize (frazionario); +0.75px di sovrapposizione evita fessure.
            using var tilePaint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
            float ts = (float)tileSize;
            foreach (var kv in results)
            {
                var (bmp, px, py) = kv.Value;
                canvas.DrawBitmap(bmp, new SKRect(px, py, px + ts + 0.75f, py + ts + 0.75f), tilePaint);
                bmp.Dispose();
            }

            return bitmap;
        }

        // Scarica i tile OSM e costruisce la bitmap della mappa per una pagina,
        // disegnandovi sopra anche i marker dei POI ricadenti nell'area.
        // Delega a RenderTilesAsync dopo aver calcolato zoom e dimensioni.
        // Disegna la mappa di una pagina in QUATTRO fasi separate e GLOBALI
        // (su tutti i percorsi/POI della pagina insieme, non un percorso per
        // volta): 1) tutte le linee, 2) decisioni di decluttering (nessun
        // disegno), 3) tutte le icone, 4) tutte le etichette. Prima le fasi
        // erano interlacciate per percorso (linea+icone+etichetta di un
        // percorso, poi il successivo): la linea di un percorso disegnato
        // DOPO finiva sopra l'etichetta di un percorso disegnato prima,
        // rendendola illeggibile — bug reale segnalato dall'utente ("ho
        // delle etichette SOTTO a delle linee"). Disegnando prima OGNI linea
        // e solo alla fine OGNI etichetta, un'etichetta non può mai finire
        // sotto una linea qualsiasi.
        private async Task<SKBitmap?> RenderMapPageAsync(MapPage page, StradarioSettings settings,
            List<PoiGroup> poiGroups, List<Percorso> percorsi)
        {
            var (pageWidthMm, pageHeightMm) = settings.GetPageDimensionsMm();
            double mapWidthMm  = pageWidthMm  - 2 * BorderMarginMm;
            double mapHeightMm = pageHeightMm - 2 * BorderMarginMm;

            int pixW = (int)(mapWidthMm  / 25.4 * settings.Dpi);
            int pixH = (int)(mapHeightMm / 25.4 * settings.Dpi);

            // Zoom + dimensione tile che rendono la scala cartografica ESATTA a questo DPI.
            var (zoom, tileSizePx) = GeoUtils.CalcScaleExactTiling(
                settings.GetScaleDenominator(), settings.Dpi, page.GeoBounds.CenterLat);

            var bitmap = await RenderTilesAsync(
                page.GeoBounds.CenterLon, page.GeoBounds.CenterLat, zoom, pixW, pixH,
                settings.GetEffectiveTileServerUrl(), tileSizePx);

            // Contrasto (solo PDF, su richiesta): applicato al raster dei tile
            // PRIMA di percorsi/POI, così le sovrapposizioni vettoriali restano nitide.
            bitmap = ApplyContrastPipeline(bitmap, settings);
            if (bitmap == null) return null;

            bool forceBlackWhite = settings.PdfContrastMode == PdfContrastMode.BlackWhite;
            double clon = page.GeoBounds.CenterLon, clat = page.GeoBounds.CenterLat;

            (double x, double y) Project(double lon, double lat) =>
                GeoUtils.GeoToBitmapPixel(lon, lat, clon, clat, zoom, tileSizePx, pixW, pixH);

            using var canvas = new SKCanvas(bitmap);

            // --- FASE 1: LINEE (tutti i percorsi) -----------------------------
            foreach (var route in percorsi)
                PercorsoRenderer.DrawLine(canvas, route, Project,
                    colorOverride: forceBlackWhite ? SKColors.Black : (SKColor?)null);

            // Segmenti di tutte le linee appena disegnate, in pixel — usati in
            // fase 2 per preferire posizioni-etichetta che non le attraversano
            // ("se possibile", richiesta esplicita dell'utente).
            var lineSegments = new List<(float x1, float y1, float x2, float y2)>();
            foreach (var route in percorsi)
            {
                var pts = route.Points.Select(p => Project(p.Lon, p.Lat)).ToList();
                for (int i = 1; i < pts.Count; i++)
                    lineSegments.Add(((float)pts[i - 1].x, (float)pts[i - 1].y, (float)pts[i].x, (float)pts[i].y));
            }

            // --- FASE 2: DECISIONI ETICHETTE (nessun disegno) -----------------
            // Priorità: POI di gruppo per primi (occupano lo spazio prima),
            // poi punti-POI inline dei percorsi, poi l'etichetta del
            // percorso stesso (solo se non ha punti-POI inline — altrimenti
            // resta soppressa, i punti-POI bastano a identificarlo).
            var occupiedLabelRects = new List<SKRect>();

            // Quando più POI (di gruppo o inline su percorsi diversi)
            // coincidono nello stesso punto con la stessa etichetta
            // testuale, va stampata una sola volta — l'icona di ciascuno
            // resta comunque disegnata in fase 3 (v. GeoUtils.LabelDedupKey).
            var seenLabelKeys = new HashSet<(string Label, long LonKey, long LatKey)>();

            var groupLabelPlacement = new Dictionary<PoiItem, (float tx, float ty, float textSize)?>();
            foreach (var group in poiGroups)
                foreach (var item in group.Items)
                {
                    var (gx, gy) = Project(item.Lon, item.Lat);
                    if (gx < -PoiMarkerSizePx || gx > pixW + PoiMarkerSizePx ||
                        gy < -PoiMarkerSizePx || gy > pixH + PoiMarkerSizePx)
                        continue;
                    bool isDuplicateLabel = !string.IsNullOrWhiteSpace(item.Label)
                        && !seenLabelKeys.Add((item.Label, GeoUtils.LabelDedupKey(item.Lon), GeoUtils.LabelDedupKey(item.Lat)));
                    groupLabelPlacement[item] = isDuplicateLabel ? null : PoiIconRenderer.TryPlaceLabel(
                        item.Label, (float)gx, (float)gy, PoiMarkerSizePx, occupiedLabelRects, lineSegments);
                }

            var routeInlinePlacement = new Dictionary<GeoPoint, (float tx, float ty, float textSize)?>();
            var routeLabelPlacement  = new Dictionary<Percorso, (float tx, float ty, float textSize)?>();
            foreach (var route in percorsi)
            {
                if (route.Points.Count == 0) continue;
                var pts = route.Points.Select(p => Project(p.Lon, p.Lat)).ToList();
                bool hasInlinePoi = false;

                for (int i = 0; i < route.Points.Count; i++)
                {
                    var gp = route.Points[i];
                    if (!gp.IsPoi) continue;
                    hasInlinePoi = true;
                    bool isDuplicateLabel = !string.IsNullOrWhiteSpace(gp.PoiLabel)
                        && !seenLabelKeys.Add((gp.PoiLabel, GeoUtils.LabelDedupKey(gp.Lon), GeoUtils.LabelDedupKey(gp.Lat)));
                    routeInlinePlacement[gp] = isDuplicateLabel ? null : PoiIconRenderer.TryPlaceLabel(
                        gp.PoiLabel, (float)pts[i].x, (float)pts[i].y,
                        PercorsoRenderer.InlinePoiMarkerSizePx, occupiedLabelRects, lineSegments);
                }

                if (!hasInlinePoi && !string.IsNullOrWhiteSpace(route.Label))
                {
                    // Ancora nel baricentro (pesato per lunghezza segmento)
                    // invece del primo punto — v. GeoUtils.PolylineCentroid.
                    var (centroidLon, centroidLat) = GeoUtils.PolylineCentroid(route.Points);
                    var (ccx, ccy) = Project(centroidLon, centroidLat);
                    routeLabelPlacement[route] = PoiIconRenderer.TryPlaceLabel(
                        route.Label, (float)ccx, (float)ccy, 24f, occupiedLabelRects, lineSegments);
                }
            }

            // --- FASE 3: ICONE (tutti i percorsi, poi tutti i POI di gruppo) -
            foreach (var route in percorsi)
                PercorsoRenderer.DrawVerticesOnly(canvas, route, Project,
                    colorOverride: forceBlackWhite ? SKColors.Black : (SKColor?)null);

            foreach (var group in poiGroups)
            {
                var color = forceBlackWhite ? SKColors.Black : (SKColor?)null;
                foreach (var item in group.Items)
                {
                    if (!groupLabelPlacement.ContainsKey(item)) continue; // fuori pagina
                    var (x, y) = Project(item.Lon, item.Lat);
                    PoiIconRenderer.Draw(canvas, item.Icon ?? PoiIconType.Pin, color, (float)x, (float)y, PoiMarkerSizePx);
                }
            }

            // --- FASE 4: ETICHETTE (tutte, usando le posizioni di fase 2) ----
            foreach (var route in percorsi)
            {
                var routeColor = forceBlackWhite ? SKColors.Black : PercorsoRenderer.ParseColor(route.ColorHex);
                if (routeLabelPlacement.TryGetValue(route, out var rp) && rp is { } r)
                    PoiIconRenderer.DrawHaloText(canvas, route.Label, r.tx, r.ty, r.textSize);

                foreach (var gp in route.Points)
                {
                    if (!gp.IsPoi) continue;
                    if (routeInlinePlacement.TryGetValue(gp, out var ip) && ip is { } p)
                        PoiIconRenderer.DrawHaloText(canvas, gp.PoiLabel, p.tx, p.ty, p.textSize);
                }
            }

            foreach (var group in poiGroups)
                foreach (var item in group.Items)
                    if (groupLabelPlacement.TryGetValue(item, out var gp2) && gp2 is { } p2)
                        PoiIconRenderer.DrawHaloText(canvas, item.Label, p2.tx, p2.ty, p2.textSize);

            return bitmap;
        }

        // Dimensione (px) dei marker POI sui bitmap di pagina.
        private const float PoiMarkerSizePx = 26f;

        // Offset (pt) degli 8 alberi/direzioni usati da DrawOverviewPage per
        // simulare un vero alone di testo con XGraphics (vedi
        // DrawHaloString lì dentro).
        private static readonly (double dx, double dy)[] HaloOffsets =
        {
            (-1, -1), (0, -1), (1, -1),
            (-1,  0),          (1,  0),
            (-1,  1), (0,  1), (1,  1)
        };

        // Versione XRect/double dello stesso test usato da
        // PoiIconRenderer.TryPlaceLabel (SKRect/float) per la mappa
        // riassuntiva (backend XGraphics): vero se il segmento (x1,y1)-(x2,y2)
        // attraversa (anche solo di striscio) il rettangolo r.
        private static bool SegmentIntersectsRect(double x1, double y1, double x2, double y2, XRect r)
        {
            if (Math.Max(x1, x2) < r.Left || Math.Min(x1, x2) > r.Right ||
                Math.Max(y1, y2) < r.Top  || Math.Min(y1, y2) > r.Bottom)
                return false;
            if ((x1 >= r.Left && x1 <= r.Right && y1 >= r.Top && y1 <= r.Bottom) ||
                (x2 >= r.Left && x2 <= r.Right && y2 >= r.Top && y2 <= r.Bottom))
                return true;
            return SegmentsIntersect(x1, y1, x2, y2, r.Left,  r.Top,    r.Right, r.Top)
                || SegmentsIntersect(x1, y1, x2, y2, r.Right, r.Top,    r.Right, r.Bottom)
                || SegmentsIntersect(x1, y1, x2, y2, r.Right, r.Bottom, r.Left,  r.Bottom)
                || SegmentsIntersect(x1, y1, x2, y2, r.Left,  r.Bottom, r.Left,  r.Top);
        }

        private static bool SegmentsIntersect(
            double ax1, double ay1, double ax2, double ay2,
            double bx1, double by1, double bx2, double by2)
        {
            double d1 = Cross(bx2 - bx1, by2 - by1, ax1 - bx1, ay1 - by1);
            double d2 = Cross(bx2 - bx1, by2 - by1, ax2 - bx1, ay2 - by1);
            double d3 = Cross(ax2 - ax1, ay2 - ay1, bx1 - ax1, by1 - ay1);
            double d4 = Cross(ax2 - ax1, ay2 - ay1, bx2 - ax1, by2 - ay1);
            return (d1 > 0) != (d2 > 0) && (d3 > 0) != (d4 > 0);
        }

        private static double Cross(double ax, double ay, double bx, double by) => ax * by - ay * bx;

        // Disegna la pagina PDF: mappa + bordi con pagine adiacenti
        private void DrawMapPage(
            PdfPage pdfPage,
            SKBitmap? mapBitmap,
            MapPage page,
            AdjacentPages adjacent,
            StradarioSettings settings)
        {
            using var gfx = XGraphics.FromPdfPage(pdfPage);
            double w = pdfPage.Width.Point;
            double h = pdfPage.Height.Point;

            // Converti margine da mm a punti PDF (1 mm = 2.8346 pt)
            double marginPt = BorderMarginMm * 2.8346;

            // Area mappa in punti PDF
            double mapX = marginPt;
            double mapY = marginPt;
            double mapW = w - 2 * marginPt;
            double mapH = h - 2 * marginPt;

            // Disegna la bitmap della mappa
            if (mapBitmap != null)
            {
                using var ms  = new MemoryStream();
                mapBitmap.Encode(ms, SKEncodedImageFormat.Png, 90);
                ms.Position = 0;
                var xImg = XImage.FromStream(() => new MemoryStream(ms.ToArray()));
                gfx.DrawImage(xImg, mapX, mapY, mapW, mapH);
            }
            else
            {
                gfx.DrawRectangle(XBrushes.LightGray, mapX, mapY, mapW, mapH);
            }

            // Bordo nero attorno all'area mappa
            gfx.DrawRectangle(XPens.Black, mapX, mapY, mapW, mapH);

            // Font per i bordi
            var borderFont = new XFont("Arial", 7, XFontStyle.Bold);
            var numFont    = new XFont("Arial", 11, XFontStyle.Bold);

            // ---- Bordo NORD ----
            DrawBorderStrip(gfx, 0, 0, w, marginPt,
                adjacent.North != null ? $"▲ pag. {adjacent.North.PageNumber}  {adjacent.North.Label}" : "▲",
                borderFont, isVertical: false);

            // ---- Bordo SUD ----
            DrawBorderStrip(gfx, 0, h - marginPt, w, marginPt,
                adjacent.South != null ? $"▼ pag. {adjacent.South.PageNumber}  {adjacent.South.Label}" : "▼",
                borderFont, isVertical: false);

            // ---- Bordo OVEST ----
            DrawBorderStrip(gfx, 0, 0, marginPt, h,
                adjacent.West != null ? $"◄ pag. {adjacent.West.PageNumber}  {adjacent.West.Label}" : "◄",
                borderFont, isVertical: true);

            // ---- Bordo EST ----
            DrawBorderStrip(gfx, w - marginPt, 0, marginPt, h,
                adjacent.East != null ? $"pag. {adjacent.East.PageNumber}  {adjacent.East.Label} ►" : "►",
                borderFont, isVertical: true);

            // Numero di pagina e label in alto a sinistra (nell'area mappa)
            string header = $"  {page.PageNumber} - {page.Label}";
            gfx.DrawString(header, numFont, XBrushes.Black,
                new XRect(mapX + 4, mapY + 4, mapW, 20), XStringFormats.TopLeft);

            // Coordinate centro in basso a destra
            var coordFont = new XFont("Arial", 7);
            string coords = $"{page.GeoBounds.CenterLon:F4}°E  {page.GeoBounds.CenterLat:F4}°N";
            gfx.DrawString(coords, coordFont, XBrushes.Black,
                new XRect(mapX, mapY + mapH - 14, mapW - 4, 14), XStringFormats.BottomRight);

            // Righello / barra di scala grafica: nella fascia di margine SUD,
            // sotto l'area mappa (non più sovrapposto alla mappa stessa).
            DrawScaleBar(gfx, settings, mapX, h - marginPt, mapW, marginPt);
        }

        // Disegna un righello graduato ("10 cm = X km") nella fascia di margine
        // sotto la mappa, allineato a sinistra (il centro/destra della fascia
        // restano liberi per il riferimento "▼ pag. N" già centrato da
        // DrawBorderStrip). La lunghezza reale è calcolata sulla scala richiesta:
        // poiché il rendering rispetta la scala esatta, la lunghezza scelta di
        // carta corrisponde davvero a questa distanza.
        private void DrawScaleBar(XGraphics gfx, StradarioSettings settings,
            double stripX, double stripY, double stripW, double stripH)
        {
            const double MmToPt = 2.8346; // 1 mm in punti PDF
            int scaleDenom = settings.GetScaleDenominator();

            // Lunghezza del righello sulla carta: prova 10/5/2 cm finché non entra
            // nello spazio disponibile a sinistra della fascia (lascia libero il
            // resto della fascia per il testo centrato dei bordi).
            double maxBarLenPt = stripW * 0.42 - 16;
            double barCm = 10.0;
            foreach (double candidate in new[] { 10.0, 5.0, 2.0, 1.0 })
            {
                if (candidate * 10.0 * MmToPt <= maxBarLenPt)
                {
                    barCm = candidate;
                    break;
                }
                barCm = candidate; // ultima spiaggia: usa comunque la più piccola
            }
            double barLenPt = barCm * 10.0 * MmToPt;

            // Distanza reale corrispondente: barCm/100 metri * denominatore scala.
            double realMeters = barCm / 100.0 * scaleDenom;
            string realLabel  = realMeters >= 1000.0
                ? $"{realMeters / 1000.0:0.###} km"
                : $"{realMeters:0} m";

            double barH = 1.5 * MmToPt;   // 1.5 mm: metà dell'altezza precedente (3 mm)

            var tickFont = new XFont("Arial", 5.0);

            // Blocco (tacche + barra + didascalia) centrato verticalmente nella fascia.
            double tickRowH    = 7.0;
            double captionRowH = 7.0;
            double blockH      = tickRowH + barH + captionRowH + 2.0;
            double x0 = stripX + 8;
            double y0 = stripY + (stripH - blockH) / 2.0 + tickRowH;

            // Barra suddivisa in segmenti da 1 cm, alternati nero/bianco.
            int    segs   = Math.Max(1, (int)Math.Round(barCm));
            double segLen = barLenPt / segs;
            for (int i = 0; i < segs; i++)
                gfx.DrawRectangle(i % 2 == 0 ? XBrushes.Black : XBrushes.White,
                    x0 + i * segLen, y0, segLen, barH);
            gfx.DrawRectangle(XPens.Black, x0, y0, barLenPt, barH);

            // Estremi: 0 a sinistra, distanza reale a destra della barra.
            gfx.DrawString("0", tickFont, XBrushes.Black,
                new XRect(x0 - 8, y0 - tickRowH, 16, tickRowH), XStringFormats.TopCenter);
            gfx.DrawString(realLabel, tickFont, XBrushes.Black,
                new XRect(x0 + barLenPt - 40, y0 - tickRowH, 44, tickRowH), XStringFormats.TopRight);

            // Didascalia sotto la barra.
            gfx.DrawString($"{barCm:0} cm = {realLabel}  (scala {settings.GetScaleLabel()})",
                tickFont, XBrushes.Black,
                new XRect(x0, y0 + barH + 1, barLenPt + 70, captionRowH), XStringFormats.TopLeft);
        }

        // Disegna una striscia di bordo con sfondo grigio chiaro e testo centrato.
        // Il riferimento pagina adiacente ("▲ pag. N  Etichetta") è testo
        // arbitrario dell'utente: a font fisso poteva uscire dai bordi della
        // striscia con etichette lunghe (nessun controllo prima) — ora il
        // font si rimpicciolisce (fino a MinBorderFontSize) per entrare su
        // una riga, e se anche così non basta viene troncato con "…".
        private const double MinBorderFontSize = 5.5;

        private void DrawBorderStrip(XGraphics gfx, double x, double y, double w, double h,
            string text, XFont font, bool isVertical)
        {
            gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(230, 230, 230)), x, y, w, h);
            gfx.DrawRectangle(XPens.Gray, x, y, w, h);

            // Dopo la rotazione di 90° per i bordi laterali, il testo scorre
            // lungo `h` (l'altezza della pagina, ampia) — la larghezza
            // disponibile per il fit è quindi h per i bordi verticali, w per
            // quelli orizzontali (dove il testo non ruota).
            double availableWidth = (isVertical ? h : w) - 12;
            var (fitFont, fitText) = FitTextSingleLine(gfx, text, font, availableWidth, MinBorderFontSize);

            if (isVertical)
            {
                // Testo ruotato 90° per i bordi laterali
                gfx.Save();
                gfx.TranslateTransform(x + w / 2, y + h / 2);
                gfx.RotateTransform(-90);
                gfx.DrawString(fitText, fitFont, XBrushes.Black,
                    new XRect(-h / 2, -w / 2, h, w), XStringFormats.Center);
                gfx.Restore();
            }
            else
            {
                gfx.DrawString(fitText, fitFont, XBrushes.Black,
                    new XRect(x, y, w, h), XStringFormats.Center);
            }
        }
    }
}
