using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmrauschDITSuite.Core.Theming
{
    public sealed record CityLocation(string Name, string Country, double Latitude, double Longitude)
    {
        public string DisplayName => $"{Name}, {Country}";
        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// Bundled offline city table for "By sun" automatic theme scheduling (zero network calls).
    /// Covers major German, European, and international film production hubs.
    /// </summary>
    public static class CityCatalog
    {
        public static IReadOnlyList<CityLocation> Cities { get; } = new List<CityLocation>
        {
            // Germany (DACH & local Filmrausch hubs first)
            new("Neustrelitz", "Germany", 53.3636, 13.0638),
            new("Berlin", "Germany", 52.5200, 13.4050),
            new("Potsdam", "Germany", 52.3906, 13.0645),
            new("Hamburg", "Germany", 53.5511, 9.9937),
            new("Munich", "Germany", 48.1351, 11.5820),
            new("Cologne", "Germany", 50.9375, 6.9603),
            new("Frankfurt", "Germany", 50.1109, 8.6821),
            new("Leipzig", "Germany", 51.3397, 12.3731),
            new("Dresden", "Germany", 51.0504, 13.7373),
            new("Stuttgart", "Germany", 48.7758, 9.1829),
            new("Düsseldorf", "Germany", 51.2277, 6.7735),
            new("Nuremberg", "Germany", 49.4521, 11.0767),
            new("Hanover", "Germany", 52.3759, 9.7320),
            new("Bremen", "Germany", 53.0793, 8.8017),
            new("Rostock", "Germany", 54.0924, 12.0991),
            new("Schwerin", "Germany", 53.6355, 11.4012),
            new("Kiel", "Germany", 54.3233, 10.1228),
            new("Freiburg", "Germany", 47.9990, 7.8421),
            new("Mainz", "Germany", 49.9929, 8.2473),
            new("Erfurt", "Germany", 50.9848, 11.0299),
            new("Vienna", "Austria", 48.2082, 16.3738),
            new("Salzburg", "Austria", 47.8095, 13.0550),
            new("Graz", "Austria", 47.0707, 15.4395),
            new("Innsbruck", "Austria", 47.2692, 11.4041),
            new("Zurich", "Switzerland", 47.3769, 8.5417),
            new("Geneva", "Switzerland", 46.2044, 6.1432),
            new("Basel", "Switzerland", 47.5596, 7.5886),
            new("Bern", "Switzerland", 46.9480, 7.4474),

            // Europe
            new("London", "United Kingdom", 51.5074, -0.1278),
            new("Manchester", "United Kingdom", 53.4808, -2.2426),
            new("Edinburgh", "United Kingdom", 55.9533, -3.1883),
            new("Dublin", "Ireland", 53.3498, -6.2603),
            new("Paris", "France", 48.8566, 2.3522),
            new("Lyon", "France", 45.7640, 4.8357),
            new("Marseille", "France", 43.2965, 5.3698),
            new("Amsterdam", "Netherlands", 52.3676, 4.9041),
            new("Brussels", "Belgium", 50.8503, 4.3517),
            new("Luxembourg", "Luxembourg", 49.6116, 6.1319),
            new("Prague", "Czechia", 50.0755, 14.4378),
            new("Warsaw", "Poland", 52.2297, 21.0122),
            new("Krakow", "Poland", 50.0647, 19.9450),
            new("Budapest", "Hungary", 47.4979, 19.0402),
            new("Copenhagen", "Denmark", 55.6761, 12.5683),
            new("Stockholm", "Sweden", 59.3293, 18.0686),
            new("Gothenburg", "Sweden", 57.7089, 11.9746),
            new("Oslo", "Norway", 59.9139, 10.7522),
            new("Bergen", "Norway", 60.3913, 5.3221),
            new("Tromsø", "Norway", 69.6492, 18.9553),
            new("Helsinki", "Finland", 60.1699, 24.9384),
            new("Reykjavik", "Iceland", 64.1466, -21.9426),
            new("Rome", "Italy", 41.9028, 12.4964),
            new("Milan", "Italy", 45.4642, 9.1900),
            new("Venice", "Italy", 45.4408, 12.3155),
            new("Madrid", "Spain", 40.4168, -3.7038),
            new("Barcelona", "Spain", 41.3874, 2.1686),
            new("Lisbon", "Portugal", 38.7223, -9.1393),
            new("Athens", "Greece", 37.9838, 23.7275),
            new("Istanbul", "Turkey", 41.0082, 28.9784),
            new("Zagreb", "Croatia", 45.8150, 15.9819),
            new("Ljubljana", "Slovenia", 46.0569, 14.5058),
            new("Bucharest", "Romania", 44.4268, 26.1025),
            new("Sofia", "Bulgaria", 42.6977, 23.3219),

            // Americas, Asia-Pacific & Africa
            new("New York", "USA", 40.7128, -74.0060),
            new("Los Angeles", "USA", 34.0522, -118.2437),
            new("Atlanta", "USA", 33.7490, -84.3880),
            new("Chicago", "USA", 41.8781, -87.6298),
            new("San Francisco", "USA", 37.7749, -122.4194),
            new("Austin", "USA", 30.2672, -97.7431),
            new("Toronto", "Canada", 43.6532, -79.3832),
            new("Vancouver", "Canada", 49.2827, -123.1207),
            new("Montreal", "Canada", 45.5017, -73.5673),
            new("Mexico City", "Mexico", 19.4326, -99.1332),
            new("São Paulo", "Brazil", -23.5505, -46.6333),
            new("Buenos Aires", "Argentina", -34.6037, -58.3816),
            new("Cape Town", "South Africa", -33.9249, 18.4241),
            new("Dubai", "UAE", 25.2048, 55.2708),
            new("Mumbai", "India", 19.0760, 72.8777),
            new("Tokyo", "Japan", 35.6762, 139.6503),
            new("Seoul", "South Korea", 37.5665, 126.9780),
            new("Singapore", "Singapore", 1.3521, 103.8198),
            new("Sydney", "Australia", -33.8688, 151.2093),
            new("Melbourne", "Australia", -37.8136, 144.9631),
            new("Wellington", "New Zealand", -41.2865, 174.7762)
        };

        public static IReadOnlyList<CityLocation> Search(string? query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return Cities;

            string q = query.Trim();
            return Cities
                .Where(c => c.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public static CityLocation? FindByDisplayName(string? displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName)) return null;
            return Cities.FirstOrDefault(c =>
                string.Equals(c.DisplayName, displayName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Name, displayName.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }
}
