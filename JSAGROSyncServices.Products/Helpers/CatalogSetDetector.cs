using JSAGROSyncServices.Contracts.DTOs.Allegro;
using JSAGROSyncServices.Contracts.Models;
using System.Net;
using System.Text.RegularExpressions;

namespace JSAGROSyncServices.Products.Helpers
{
    /// <summary>
    /// Rozpoznaje produkt z katalogu Allegro, który jest zestawem kilku części, gdy nasz towar to pojedyncza część.
    ///
    /// Przewód pompy wody 34821422U (Rolmar) stał pod produktem z katalogu, którego nazwa i parametry opisywały
    /// sam przewód (ten sam EAN, nasz numer w "Numerze katalogowym oryginału"), a zdjęcie i opis - cały
    /// "Zestaw przewodów układu chłodzenia C-360 3p" z listą czterech przewodów i ośmiu opasek. Numery i EAN tego
    /// nie wychwycą, więc patrzymy na to, co produkt z katalogu mówi o swoim składzie: nazwę i opis.
    /// </summary>
    internal static class CatalogSetDetector
    {
        /// <summary>Słowa nazwy, które czynią z towaru zestaw (po <see cref="ParameterFallbacks.Key"/>: małe litery, bez polskich znaków).</summary>
        private static readonly HashSet<string> SetWords = new(StringComparer.Ordinal)
        {
            "zestaw", "zestawy", "zestawu", "zestawow", "komplet", "komplety", "kompletu", "kpl", "kmpl", "kompl"
        };

        /// <summary>Jednostki sprzedaży oznaczające komplet.</summary>
        private static readonly HashSet<string> SetUnits = new(StringComparer.Ordinal)
        {
            "kpl", "kompl", "komplet", "zestaw", "zest", "set"
        };

        /// <summary>
        /// Zwroty, którymi opis wylicza skład zestawu ("W skład zestawu wchodzi:", "Zestaw zawiera:").
        /// Samo "w zestawie" pomijamy - pojedyncza część też bywa "w zestawie ze śrubą".
        /// </summary>
        private static readonly string[] CompositionPhrases =
        [
            "w sklad zestawu", "w skladzie zestawu", "w sklad kompletu", "w skladzie kompletu",
            "zestaw zawiera", "komplet zawiera", "zestaw obejmuje", "komplet obejmuje",
            "zawartosc zestawu", "zawartosc kompletu", "sklad zestawu", "sklad kompletu",
            "zestaw sklada sie", "komplet sklada sie", "elementy zestawu", "elementy kompletu",
            "zestaw zawiera nastepujace", "w zestawie znajduja sie nastepujace"
        ];

        private static readonly Regex Heading = new(@"<h[1-3][^>]*>(.*?)</h[1-3]>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex Tag = new(@"<[^>]*>", RegexOptions.Compiled);
        private static readonly Regex Words = new(@"[^\p{L}\d]+", RegexOptions.Compiled);

        /// <summary>
        /// Sprzeczność "zestaw w katalogu, pojedyncza część u nas" z krótkim uzasadnieniem albo <c>null</c>.
        /// Gdy nasz towar sam jest kompletem (nazwa, jednostka, opis), niczego nie rozstrzygamy.
        /// </summary>
        public static string? Conflict(SearchProdustsResponse.Product candidate, RolmarProduct product)
        {
            if (IsSet(product))
                return null;

            return SetEvidence(candidate);
        }

        /// <summary>Czy nasz towar jest kompletem: mówi o tym nazwa, jednostka albo opis.</summary>
        public static bool IsSet(RolmarProduct product) =>
            HasSetWord(product.Name)
            || SetUnits.Contains(ParameterFallbacks.Key(product.Unit).TrimEnd('.'))
            || DescribesComposition(product.Description) != null;

        /// <summary>Dlaczego produkt z katalogu jest zestawem albo <c>null</c>.</summary>
        public static string? SetEvidence(SearchProdustsResponse.Product candidate)
        {
            if (HasSetWord(candidate.Name))
                return "zestaw w nazwie";

            var html = string.Join(" ", (candidate.Description?.Sections ?? [])
                .SelectMany(s => s.Items)
                .Where(i => !string.IsNullOrWhiteSpace(i.Content))
                .Select(i => i.Content));

            return DescribesComposition(html);
        }

        /// <summary>Czy w nazwie jest słowo "zestaw", "komplet", "kpl" (jako osobne słowo).</summary>
        public static bool HasSetWord(string? name) =>
            Words.Split(ParameterFallbacks.Key(name)).Any(SetWords.Contains);

        /// <summary>
        /// Opis wylicza skład zestawu albo jego nagłówek zaczyna się od "Zestaw"/"Komplet". Zwraca uzasadnienie.
        /// </summary>
        public static string? DescribesComposition(string? html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return null;

            foreach (Match heading in Heading.Matches(html))
            {
                var first = Words.Split(PlainKey(heading.Groups[1].Value)).FirstOrDefault(w => w.Length > 0);

                if (first != null && SetWords.Contains(first))
                    return "opis: nagłówek \"" + Shorten(PlainText(heading.Groups[1].Value)) + "\"";
            }

            var text = " " + string.Join(' ', Words.Split(PlainKey(html)).Where(w => w.Length > 0)) + " ";

            foreach (var phrase in CompositionPhrases)
            {
                if (text.Contains(" " + phrase + " ", StringComparison.Ordinal))
                    return "opis: \"" + phrase + "\"";
            }

            return null;
        }

        private static string PlainText(string html) =>
            WebUtility.HtmlDecode(Tag.Replace(html, " ")).Replace(' ', ' ').Trim();

        private static string PlainKey(string html) => ParameterFallbacks.Key(PlainText(html));

        private static string Shorten(string value)
        {
            value = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return value.Length <= 60 ? value : value[..60] + "...";
        }
    }
}
