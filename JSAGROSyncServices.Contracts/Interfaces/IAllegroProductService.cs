namespace JSAGROSyncServices.Contracts.Interfaces
{
    /// <summary>
    /// Produkt z katalogu Allegro dopasowany do produktu dostawcy. <c>ProductId</c> równy <c>null</c>
    /// oznacza brak dopasowania.
    /// </summary>
    public sealed record CatalogProductMatch(string? ProductId, string? CategoryId, string? Name)
    {
        /// <summary>Siła dopasowania (im wyżej, tym pewniej to nasz towar) - porównuje kandydatów między wyszukiwaniami.</summary>
        public int Rank { get; init; }

        public static readonly CatalogProductMatch None = new(null, null, null);
    }

    public interface IAllegroProductService
    {
        Task SearchProducts(CancellationToken ct = default);

        /// <summary>
        /// Szuka produktu w katalogu Allegro: najpierw po EAN, potem po numerze katalogowym.
        /// Zwraca id produktu i jego kategorię tylko wtedy, gdy numer katalogowy albo EAN znalezionego
        /// produktu zgadza się z naszym - inaczej (null, null). Wyszukiwarka Allegro dopasowuje
        /// przybliżenie i bez tego sprawdzenia podpinała produkty niemające z naszym nic wspólnego.
        /// </summary>
        /// <param name="product">Produkt dostawcy.</param>
        /// <param name="ct">Token anulowania.</param>
        /// <param name="excludedIds">Id produktów z katalogu, których nie wolno zwrócić (np. bieżący, niekompletny).</param>
        /// <param name="requiredParameters">
        /// Nazwy parametrów, które produkt z katalogu musi mieć uzupełnione - te, których brak zgłosiło Allegro.
        /// </param>
        Task<CatalogProductMatch> FindCatalogProduct(Models.RolmarProduct product, CancellationToken ct,
            IReadOnlyCollection<string>? excludedIds = null, IReadOnlyCollection<string>? requiredParameters = null);

        /// <summary>Parametry kategorii Allegro (z pamięci podręcznej). <c>null</c>, gdy nie udało się ich pobrać.</summary>
        Task<IReadOnlyList<DTOs.Allegro.CategoryParameterItem>?> GetCategoryParameters(string categoryId, CancellationToken ct);
    }
}
