// =============================================================================
// Services/DayMapSketch.cs
//
// SINOSSI: Schizzo vettoriale di una giornata del "Piano di viaggio" PDF:
//   solo le linee dei percorsi del giorno e i punti numerati nell'ordine di
//   visita, su fondo bianco con barra di scala (niente tile: scelta
//   dell'utente). Se si sa dove si dorme, ciò che dista più di LocalRadiusKm
//   resta fuori, così un volo o un trasferimento lungo non schiaccia i punti
//   locali in un angolo.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using PdfSharpCore.Drawing;
using SkiaSharp;
using StradarioApp.Models;

namespace StradarioApp.Services
{
    public class DayMapSketch
    {
        public const double Width  = 170;
        public const double Height = 120;
        public const double BadgeRadius = 5;

        private const double LocalRadiusKm = 150;
        private const double SamePlaceKm   = 0.08;
        private const double Padding       = 12;

        private readonly List<(double Lat, double Lon, PoiIconType Icon)> _markers = new();
        private readonly List<(string ColorHex, List<(double Lat, double Lon)> Points)> _lines = new();

        // Null se non c'è niente da disegnare (meno di due posizioni distinte).
        public static DayMapSketch? Build(DateTime day, List<ItineraryEntry> dayEntries,
            List<PoiGroup> poiGroups, List<Percorso> percorsi)
        {
            var center = DayLocation.OvernightPosition(day, poiGroups);
            bool IsLocal(double lat, double lon) =>
                center == null || Km(center.Value.Lat, center.Value.Lon, lat, lon) <= LocalRadiusKm;

            var sketch = new DayMapSketch();
            void AddMarker(double lat, double lon, PoiIconType icon)
            {
                if (IsLocal(lat, lon) && sketch.NumberAt(lat, lon) == null)
                    sketch._markers.Add((lat, lon, icon));
            }

            foreach (var entry in dayEntries)
            {
                if (!entry.IsRoute) AddMarker(entry.Lat, entry.Lon, entry.Icon);
                foreach (var np in entry.NestedPoints ?? new List<ItineraryNestedPoint>())
                    AddMarker(np.Lat, np.Lon, np.Icon);
            }

            foreach (var route in percorsi.Where(r => (r.StartDateTime ?? r.EndDateTime)?.Date == day))
            {
                var run = new List<(double, double)>();
                void Flush()
                {
                    if (run.Count > 1) sketch._lines.Add((route.ColorHex, run));
                    run = new List<(double, double)>();
                }
                foreach (var p in route.Points)
                {
                    if (IsLocal(p.Lat, p.Lon)) run.Add((p.Lat, p.Lon));
                    else Flush();
                }
                Flush();
            }

            var all = sketch.AllPoints().ToList();
            return all.Any(p => Km(all[0].Lat, all[0].Lon, p.Lat, p.Lon) > SamePlaceKm) ? sketch : null;
        }

        // Numero (da 1) del punto in quella posizione, o null se non è in mappa.
        public int? NumberAt(double lat, double lon)
        {
            int i = _markers.FindIndex(m => Km(m.Lat, m.Lon, lat, lon) <= SamePlaceKm);
            return i < 0 ? null : i + 1;
        }

        public void Draw(XGraphics gfx, double x, double y)
        {
            var all = AllPoints().ToList();
            double cos    = Math.Cos(all.Average(p => p.Lat) * Math.PI / 180);
            double kmMinX = all.Min(p => p.Lon * 111.32 * cos), kmMaxX = all.Max(p => p.Lon * 111.32 * cos);
            double kmMinY = all.Min(p => p.Lat * 111.32),       kmMaxY = all.Max(p => p.Lat * 111.32);
            // Punti per km: stessa scala sui due assi, almeno 500 m inquadrati.
            double scale = Math.Min((Width  - 2 * Padding) / Math.Max(kmMaxX - kmMinX, 0.5),
                                    (Height - 2 * Padding - 6) / Math.Max(kmMaxY - kmMinY, 0.5));
            XPoint Project(double lat, double lon) => new(
                x + Width  / 2 + (lon * 111.32 * cos - (kmMinX + kmMaxX) / 2) * scale,
                y + (Height - 6) / 2 - (lat * 111.32 - (kmMinY + kmMaxY) / 2) * scale);

            gfx.DrawRectangle(new XPen(XColor.FromArgb(190, 190, 190), 0.6), x, y, Width, Height);

            foreach (var (colorHex, points) in _lines)
            {
                var pen = new XPen(ToColor(SKColor.TryParse(colorHex, out var c) ? c : SKColors.Gray), 1.4)
                    { LineJoin = XLineJoin.Round };
                gfx.DrawLines(pen, points.Select(p => Project(p.Lat, p.Lon)).ToArray());
            }

            DrawScaleBar(gfx, x + 6, y + Height - 6, scale);

            // Punti vicinissimi sulla carta: si allontanano quel tanto che
            // basta a leggere tutti i numeri.
            var centers = _markers.Select(m => Project(m.Lat, m.Lon)).ToArray();
            const double minDist = 2 * BadgeRadius + 0.5;
            for (int pass = 0; pass < 30; pass++)
                for (int i = 0; i < centers.Length; i++)
                    for (int j = i + 1; j < centers.Length; j++)
                    {
                        double dx = centers[j].X - centers[i].X, dy = centers[j].Y - centers[i].Y;
                        double d = Math.Sqrt(dx * dx + dy * dy);
                        if (d >= minDist) continue;
                        if (d < 0.01) { dx = 1; dy = 0; d = 1; }
                        double push = (minDist - d) / 2;
                        centers[i] = new XPoint(centers[i].X - dx / d * push, centers[i].Y - dy / d * push);
                        centers[j] = new XPoint(centers[j].X + dx / d * push, centers[j].Y + dy / d * push);
                    }

            for (int i = 0; i < centers.Length; i++)
                DrawBadge(gfx, centers[i].X, centers[i].Y, i + 1, _markers[i].Icon);
        }

        // Il tondino numerato, usato sia in mappa sia nell'elenco delle tappe.
        public static void DrawBadge(XGraphics gfx, double cx, double cy, int number, PoiIconType icon)
        {
            gfx.DrawEllipse(new XPen(XColors.White, 0.8), new XSolidBrush(ToColor(PoiIconRenderer.ColorFor(icon))),
                cx - BadgeRadius, cy - BadgeRadius, 2 * BadgeRadius, 2 * BadgeRadius);
            gfx.DrawString(number.ToString(), new XFont("Arial", 6, XFontStyle.Bold), XBrushes.White,
                new XRect(cx - BadgeRadius, cy - BadgeRadius, 2 * BadgeRadius, 2 * BadgeRadius),
                XStringFormats.Center);
        }

        private static void DrawScaleBar(XGraphics gfx, double x, double y, double scale)
        {
            double[] steps = { 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000 };
            double km = steps.LastOrDefault(s => s * scale <= Width / 3);
            if (km <= 0) return;
            var pen = new XPen(XColor.FromArgb(90, 90, 90), 0.8);
            double end = x + km * scale;
            gfx.DrawLine(pen, x, y, end, y);
            gfx.DrawLine(pen, x, y - 2, x, y + 2);
            gfx.DrawLine(pen, end, y - 2, end, y + 2);
            string text = km < 1 ? $"{km * 1000:0} m" : $"{km:0} km";
            gfx.DrawString(text, new XFont("Arial", 5.5, XFontStyle.Regular), XBrushes.DimGray,
                new XPoint(end + 3, y + 2));
        }

        private IEnumerable<(double Lat, double Lon)> AllPoints() =>
            _markers.Select(m => (m.Lat, m.Lon)).Concat(_lines.SelectMany(l => l.Points));

        private static XColor ToColor(SKColor c) => XColor.FromArgb(c.Red, c.Green, c.Blue);

        private static double Km(double lat1, double lon1, double lat2, double lon2)
        {
            double cos = Math.Cos((lat1 + lat2) / 2 * Math.PI / 180);
            return 111.32 * Math.Sqrt(Math.Pow(lat2 - lat1, 2) + Math.Pow((lon2 - lon1) * cos, 2));
        }
    }
}
