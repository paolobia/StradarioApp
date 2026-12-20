// =============================================================================
// Services/DayLocation.cs
//
// SINOSSI: "Dove sono" giorno per giorno, per le intestazioni del "Piano di
//   viaggio" PDF: "Kaohsiung - Taiwan". La posizione è quella dove si DORME
//   (POI con icona Hotel e date DateStart <= giorno < DateEnd); se nessun
//   hotel copre il giorno (notte in volo, partenza) vale l'ultima posizione
//   datata di quel giorno (POI o estremo di percorso).
//   Se la descrizione dell'hotel INIZIA con un testo in grassetto
//   ("**Sun Moon Lake** · 20/01 → ...") quello è il nome della località,
//   al posto della città più vicina (la nazione resta quella calcolata).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using StradarioApp.Models;

namespace StradarioApp.Services
{
    public static class DayLocation
    {
        // "Città - Nazione" del giorno, o null se la posizione o la città non
        // sono determinabili (es. database città non disponibile).
        public static string? Describe(DateTime day, List<PoiGroup> poiGroups, List<Percorso> percorsi)
        {
            var pos = FindPosition(day.Date, poiGroups, percorsi, out bool overnight);
            if (pos == null) return null;

            var city = CityDatabase.FindMainCity(pos.Value.Lat, pos.Value.Lon, preferMetropolis: !overnight);
            string? place = PlaceFromDescription(pos.Value.Description);
            if (city == null) return place;

            // GeoNames registra le città taiwanesi come "Chiayi City" ecc.
            string name = place ?? (city.Country == "TW" && city.Name.EndsWith(" City", StringComparison.Ordinal)
                ? city.Name[..^5]
                : city.Name);

            string country = CountryName(city.Country);
            return country.Length == 0 ? name : $"{name} - {country}";
        }

        // "**Chiayi - base per Alishan** · ..." → "Chiayi".
        private static string? PlaceFromDescription(string? description)
        {
            var match = Regex.Match(description ?? "", @"^\s*\*\*([^*\r\n]+)\*\*");
            if (!match.Success) return null;
            string place = match.Groups[1].Value.Split(" - ")[0].Trim();
            return place.Length == 0 ? null : place;
        }

        // Dove si dorme quel giorno (hotel con date che lo coprono), o null.
        public static (double Lat, double Lon)? OvernightPosition(DateTime day, List<PoiGroup> poiGroups)
        {
            var hotel = FindHotel(day.Date, poiGroups);
            return hotel == null ? null : (hotel.Lat, hotel.Lon);
        }

        // L'hotel col check-in più recente vince in caso di sovrapposizioni.
        private static PoiItem? FindHotel(DateTime day, List<PoiGroup> poiGroups) =>
            poiGroups.SelectMany(g => g.Items)
                .Where(i => i.Icon == PoiIconType.Hotel && i.DateStart.HasValue && i.DateEnd.HasValue
                            && i.DateStart.Value.Date <= day && day < i.DateEnd.Value.Date)
                .OrderByDescending(i => i.DateStart)
                .FirstOrDefault();

        private static (double Lat, double Lon, string? Description)? FindPosition(DateTime day,
            List<PoiGroup> poiGroups, List<Percorso> percorsi, out bool overnight)
        {
            var hotel = FindHotel(day, poiGroups);
            overnight = hotel != null;
            if (hotel != null) return (hotel.Lat, hotel.Lon, hotel.Description);

            var known = new List<(DateTime Time, double Lat, double Lon)>();
            void Add(DateTime? time, double lat, double lon)
            {
                if (time.HasValue && time.Value.Date == day) known.Add((time.Value, lat, lon));
            }

            foreach (var item in poiGroups.SelectMany(g => g.Items))
            {
                Add(item.DateStart, item.Lat, item.Lon);
                Add(item.DateEnd, item.Lat, item.Lon);
            }
            foreach (var route in percorsi.Where(r => r.Points.Count > 0))
            {
                Add(route.StartDateTime, route.Points[0].Lat, route.Points[0].Lon);
                Add(route.EndDateTime, route.Points[^1].Lat, route.Points[^1].Lon);
            }

            if (known.Count == 0) return null;
            var last = known.OrderBy(k => k.Time).Last();
            return (last.Lat, last.Lon, null);
        }

        // Nome inglese della nazione dal codice ISO (come i nomi delle città,
        // che GeoNames dà in inglese).
        private static string CountryName(string code)
        {
            if (code == "HK") return "Hong Kong";
            if (code == "MO") return "Macao";
            if (code.Length != 2) return code;
            try { return new RegionInfo(code).EnglishName; }
            catch (ArgumentException) { return code; }
        }
    }
}
