using JSAGROSyncServices.Contracts.Data.Enums;
using JSAGROSyncServices.Contracts.DTOs.Allegro;
using JSAGROSyncServices.Contracts.Interfaces;
using JSAGROSyncServices.Contracts.Models;
using JSAGROSyncServices.Products.Helpers;
using JSAGROSyncServices.Infrastructure.Services;
using JSAGROSyncServices.Products.Configuration;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace JSAGROSyncServices.Products.Services.Allegro
{
    /// <summary>
    /// Dopasowanie produktów dostawcy do produktów z katalogu Allegro.
    ///
    /// Wyszukiwarka Allegro jest przybliżona - na dowolną frazę potrafi zwrócić "najbliższy"
    /// produkt, choćby nie miał z naszym nic wspólnego (kod "F7F6D8" zwracał zmieniarkę płyt
    /// o numerze "4H0035108F"). Dlatego bierzemy pod uwagę kilka pierwszych wyników i podpinamy
    /// tylko ten, którego numer katalogowy albo EAN faktycznie zgadza się z naszym.
    /// </summary>
    public class AllegroProductService : IAllegroProductService
    {
        /// <summary>Ile wyników wyszukiwania sprawdzać, zanim uznamy frazę za nietrafioną.</summary>
        private const int MaxCandidates = 10;

        /// <summary>Parametry Allegro z numerem katalogowym samego produktu - najmocniejsze potwierdzenie.</summary>
        private static readonly string[] PrimaryNumberParameters =
        [
            "Numer katalogowy części",
            "Kod producenta"
        ];

        /// <summary>Parametry z numerami powiązanymi (zamienniki, numer oryginału) - słabsze, ale wciąż wiarygodne.</summary>
        private static readonly string[] SecondaryNumberParameters =
        [
            "Numer katalogowy oryginału",
            "Numery katalogowe zamienników"
        ];

        private static readonly string[] EanParameters = ["EAN (GTIN)", "EAN", "GTIN"];

        /// <summary>Parametry Allegro z marką produktu - służą do potwierdzenia trafienia po samych cyfrach.</summary>
        private static readonly string[] BrandParameters =
        [
            "Marka",
            "Producent",
            "Producent części",
            "Marka części"
        ];

        private readonly ILogger<AllegroProductService> _logger;
        private readonly AllegroApiClient _apiClient;
        private readonly IProductRepository _productRepository;
        private readonly IOfferFactory _offerFactory;
        private readonly ServiceContext _service;

        /// <summary>Numery naszych produktów (numer -> id produktów) - ładowane raz na zakres (cykl). Patrz <see cref="OtherProductNumber"/>.</summary>
        private IReadOnlyDictionary<string, int[]>? _ourNumbers;
        private readonly SemaphoreSlim _ourNumbersGate = new(1, 1);

        public AllegroProductService(
            ILogger<AllegroProductService> logger,
            AllegroApiClient apiClient,
            IProductRepository productRepository,
            IOfferFactory offerFactory,
            ServiceContext serviceContext)
        {
            _logger = logger;
            _apiClient = apiClient;
            _productRepository = productRepository;
            _offerFactory = offerFactory;
            _service = serviceContext;
        }

        /// <summary>
        /// Czy produkt z katalogu musi mieć własne zdjęcia. Dotyczy dostawców, którzy nie wysyłają
        /// swojej galerii (Inter Cars): oferta bierze zdjęcia z produktu, więc podpięcie jej pod
        /// produkt bez zdjęć kończy się odrzuceniem - Allegro wymaga co najmniej jednego.
        /// </summary>
        private bool RequiresCatalogImages => !_offerFactory.UsesOwnImages;

        public async Task SearchProducts(CancellationToken ct = default)
        {
            // Najpierw sprawdzamy istniejące powiązania - odpięte produkty wyszukiwanie obsłuży jeszcze w tym cyklu.
            await VerifyLinksAsync(ct);

            var products = await _productRepository.GetNotExistingProductsInAllegro(ct);

            if (products.Count == 0)
            {
                _logger.LogInformation("Allegro product search: nothing to look up.");
                return;
            }

            _logger.LogInformation("Allegro product search: {Count} products to look up.", products.Count);

            await LoadSpecifications(products, ct);

            int found = 0, notFound = 0, failed = 0;

            // Produkty, ktore odpytalismy - niezaleznie od wyniku. Nieznalezionych nie
            // odpytujemy ponownie w kazdym cyklu, tylko po uplywie okresu karencji.
            var searched = new ConcurrentBag<int>();
            var sw = Stopwatch.StartNew();

            await Parallel.ForEachAsync(
                products,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 5,
                    CancellationToken = ct
                },
                async (product, token) =>
                {
                    try
                    {
                        var allegroProduct = await FindCatalogProduct(product, token);

                        searched.Add(product.Id);

                        if (allegroProduct.ProductId == null || allegroProduct.CategoryId == null)
                        {
                            Interlocked.Increment(ref notFound);
                            _logger.LogDebug("Product not found on Allegro. EAN: {Ean}, Code: {Code}", product.Ean, product.Code);
                            return;
                        }

                        await _productRepository.UpdateProductAllegroId(product.Id, allegroProduct.ProductId, allegroProduct.CategoryId, allegroProduct.Name, token);

                        Interlocked.Increment(ref found);
                        _logger.LogDebug("Product {Code} matched Allegro product {AllegroId} in category {CategoryId}.", product.Code, allegroProduct.ProductId, allegroProduct.CategoryId);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failed);
                        _logger.LogError(ex, "Searching Allegro for product {Code} failed.", product.Code);
                    }
                });

            sw.Stop();

            if (!searched.IsEmpty)
                await _productRepository.MarkAllegroSearched(searched, ct);

            _logger.LogInformation(
                "Allegro product search: matched {Found}, not found {NotFound}, failed {Failed} of {Total}. Took {Elapsed}.",
                found, notFound, failed, products.Count, sw.Elapsed);
        }

        /// <summary>Co ile dni ponownie sprawdzać potwierdzone powiązanie (Allegro zmienia produkty w katalogu).</summary>
        private const int RecheckLinksAfterDays = 30;

        /// <summary>Ile powiązań pobieramy do sprawdzenia - wszystkie zaległe, żeby log pokazywał, ile zostało.</summary>
        private const int MaxLinksToVerify = 50000;

        /// <summary>
        /// Porcja sprawdzeń zapisywana od razu w bazie. Postęp przeżywa restart serwisu i widać go w bazie
        /// (AllegroIdVerifiedAt), a bezpiecznik ocenia każdą porcję osobno.
        /// </summary>
        private const int VerifyBatchSize = 200;

        /// <summary>
        /// Ile czasu cykl może poświęcić na weryfikację. Allegro dławi zapytania o produkty (429), więc całego
        /// katalogu nie da się sprawdzić naraz - reszta poczeka na kolejne cykle, a oferty dostają aktualizacje.
        /// </summary>
        private static readonly TimeSpan VerifyTimeBudget = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Od tylu sprawdzonych powiązań w porcji włącza się bezpiecznik. Gdy odpaść miałoby więcej niż
        /// <see cref="MaxInvalidLinksPercent"/>, to raczej błąd (API, dane dostawcy) niż stan katalogu -
        /// niczego nie odpinamy i przerywamy weryfikację, żeby nie zakończyć ofert hurtem.
        /// </summary>
        private const int MassUnlinkGuardFrom = 50;

        private const decimal MaxInvalidLinksPercent = 40m;

        /// <summary>
        /// Sprawdza istniejące powiązania z katalogiem. Powiązania sprzed reguł potwierdzania trafienia nigdy nie
        /// były weryfikowane (KR10 - odstraszacz na krety - stał pod radiem Blaupunkt "KR 10 WH"). Błędne odpina
        /// i odrzuca, a produkt trafia do wyszukiwania jeszcze w tym cyklu. Pracuje porcjami w limicie czasu.
        /// </summary>
        public async Task VerifyLinksAsync(CancellationToken ct = default)
        {
            var pending = await _productRepository.GetLinksToVerify(RecheckLinksAfterDays, MaxLinksToVerify, ct);

            if (pending.Count == 0)
                return;

            var sw = Stopwatch.StartNew();
            int confirmedTotal = 0, unlinkedTotal = 0, replacedTotal = 0, failedTotal = 0, processed = 0;

            _logger.LogInformation("Allegro product links to verify: {Pending} (time budget {Budget} min).", pending.Count, VerifyTimeBudget.TotalMinutes);

            foreach (var batch in pending.Chunk(VerifyBatchSize))
            {
                if (sw.Elapsed > VerifyTimeBudget)
                    break;

                var batchStarted = sw.Elapsed;
                var (confirmed, invalid, failed) = await VerifyBatchAsync(batch, ct);
                processed += batch.Length;
                failedTotal += failed;

                await _productRepository.MarkLinksVerified(confirmed, ct);
                confirmedTotal += confirmed.Count;

                var checkedCount = confirmed.Count + invalid.Count;

                if (checkedCount >= MassUnlinkGuardFrom && invalid.Count * 100m / checkedCount > MaxInvalidLinksPercent)
                {
                    _logger.LogError(
                        "Allegro product links: {Invalid} of {Checked} in a batch failed verification - above the {Limit}% safety limit, " +
                        "nothing unlinked and verification stopped. Examples: {Examples}",
                        invalid.Count, checkedCount, MaxInvalidLinksPercent,
                        string.Join("; ", invalid.Take(10).Select(x => $"{x.Product.Code} -> {x.CatalogName} ({x.Check.Problem})")));
                    break;
                }

                // Produkty z katalogu przypisane w tej porcji - dwa nasze produkty nie mogą dostać tego samego.
                var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var (product, catalogName, check) in invalid)
                {
                    var replacement = check.Replacement;

                    if (replacement?.ProductId != null && replacement.CategoryId != null
                        && claimed.Add(replacement.ProductId)
                        && !await _productRepository.IsAllegroIdTakenByOther(replacement.ProductId, product.Id, ct))
                    {
                        // Od razu pewniejszy produkt: stary odrzucamy (nie wróci w wyszukiwaniu), a oferta przejdzie na nowy
                        // przy najbliższej aktualizacji - bez kończenia jej po drodze.
                        await _productRepository.RejectAllegroProduct(product.Id, null, ct);
                        await _productRepository.UpdateProductAllegroId(product.Id, replacement.ProductId, replacement.CategoryId, replacement.Name, ct);
                        replacedTotal++;

                        _logger.LogWarning("Allegro product {AllegroId} \"{CatalogName}\" for {Code} \"{Name}\" replaced with {NewId} \"{NewName}\" ({Reason}).",
                            product.AllegroId, catalogName, product.Code, product.Name, replacement.ProductId, replacement.Name, check.Problem);
                        continue;
                    }

                    await _productRepository.UnlinkAllegroProduct(product.Id, null, reject: true, ct);
                    unlinkedTotal++;

                    _logger.LogWarning("Allegro product {AllegroId} \"{CatalogName}\" does not match {Code} \"{Name}\" ({Reason}) - unlinked, searching again.",
                        product.AllegroId, catalogName, product.Code, product.Name, check.Problem);
                }

                // Czas porcji pokazuje, czy Allegro dławi zapytania - ponowienia po 429 klient loguje tylko na poziomie Debug.
                _logger.LogInformation("Allegro product links verification: {Processed} of {Pending} checked ({Unlinked} unlinked, {Replaced} replaced so far, " +
                    "batch of {Batch} took {BatchSeconds:F0} s, {Failed} not checked).",
                    processed, pending.Count, unlinkedTotal, replacedTotal, batch.Length, (sw.Elapsed - batchStarted).TotalSeconds, failed);
            }

            _logger.LogInformation(
                "Allegro product links verified: {Confirmed} confirmed, {Unlinked} unlinked, {Replaced} replaced with a better catalog product, " +
                "{Failed} not checked, {Remaining} left for the next cycles. Took {Elapsed}.",
                confirmedTotal, unlinkedTotal, replacedTotal, failedTotal, pending.Count - processed + failedTotal, sw.Elapsed);
        }

        private async Task<(List<int> Confirmed, List<(RolmarProduct Product, string? CatalogName, LinkCheck Check)> Invalid, int Failed)> VerifyBatchAsync(
            IReadOnlyCollection<RolmarProduct> batch, CancellationToken ct)
        {
            var confirmed = new ConcurrentBag<int>();
            var invalid = new ConcurrentBag<(RolmarProduct Product, string? CatalogName, LinkCheck Check)>();
            var failed = 0;

            await LoadSpecifications(batch, ct);

            await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = ct }, async (product, token) =>
            {
                try
                {
                    var catalogProduct = await GetLinkedCatalogProduct(product, token);

                    // Brak odpowiedzi to także usunięty produkt - ale i chwilowy błąd; tego nie rozstrzygamy tutaj.
                    if (catalogProduct?.Id == null)
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }

                    var check = await CheckLink(product, catalogProduct, token);

                    if (check.Problem == null)
                        confirmed.Add(product.Id);
                    else
                        invalid.Add((product, catalogProduct.Name, check));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Interlocked.Increment(ref failed);
                    _logger.LogDebug(ex, "Verifying Allegro product {AllegroId} of {Code} failed.", product.AllegroId, product.Code);
                }
            });

            return (confirmed.ToList(), invalid.ToList(), failed);
        }

        /// <summary>Wynik sprawdzenia powiązania: powód odpięcia (albo <c>null</c>) i ewentualny pewniejszy produkt na zamianę.</summary>
        internal sealed record LinkCheck(string? Problem, CatalogProductMatch? Replacement)
        {
            public static readonly LinkCheck Valid = new(null, null);
        }

        /// <summary>Produkt z katalogu, pod który nasz produkt jest podpięty (<c>null</c> przy błędzie albo usuniętym produkcie).</summary>
        internal Task<SearchProdustsResponse.Product?> GetLinkedCatalogProduct(RolmarProduct product, CancellationToken ct) =>
            _apiClient.GetAsync<SearchProdustsResponse.Product>($"/sale/products/{product.AllegroId}", ct);

        /// <summary>
        /// Sprawdza istniejące powiązanie: najpierw regułami sprzeczności (<see cref="LinkProblem"/>), a gdy powiązanie
        /// nie stoi na naszym EAN-ie i numerze w "Numerze katalogowym części" - także wyszukiwaniem. Jeśli katalog ma produkt
        /// pewniej nasz, powiązanie jest błędne i dostaje go na zamianę. Tak wychwytujemy przewód 34821422U stojący pod
        /// zestawem przewodów z tym samym EAN-em, choć w katalogu jest sam przewód z numerem 34821422U.
        /// </summary>
        internal async Task<LinkCheck> CheckLink(RolmarProduct product, SearchProdustsResponse.Product catalogProduct, CancellationToken ct)
        {
            var identifiers = ProductIdentifiers(product);
            var problem = LinkProblem(catalogProduct, identifiers, product);

            var otherNumber = problem == null ? OtherProductNumber(catalogProduct, product, await OurNumbers(ct), _service.Company) : null;

            if (otherNumber != null)
                problem = $"numer katalogowy innego naszego produktu ({otherNumber})";

            if (problem != null)
                return new LinkCheck(problem, null);

            var rank = MatchRank(catalogProduct, identifiers, OwnNumbers(product), product);

            if (rank >= SufficientRank(product) || identifiers.Count == 0)
                return LinkCheck.Valid;

            var better = await FindCatalogProduct(product, ct, excludedIds: [catalogProduct.Id!]);

            if (better.ProductId == null || better.Rank <= rank)
                return LinkCheck.Valid;

            return new LinkCheck($"w katalogu jest pewniejszy produkt {better.ProductId} \"{better.Name}\" (siła dopasowania {better.Rank} wobec {rank})", better);
        }

        /// <summary>
        /// Dociąga specyfikację produktom, które przyszły bez niej (wyszukiwanie, weryfikacja powiązań).
        /// Napięcie, prąd i moc ze specyfikacji odróżniają warianty o tym samym numerze i EAN-ie.
        /// </summary>
        private async Task LoadSpecifications(IReadOnlyCollection<RolmarProduct> products, CancellationToken ct)
        {
            var missing = products.Where(p => p.Specifications == null).ToList();

            if (missing.Count == 0)
                return;

            var specifications = await _productRepository.GetSpecifications(missing.Select(p => p.Id).ToList(), ct);

            foreach (var product in missing)
                product.Specifications = specifications.TryGetValue(product.Id, out var list) ? list : [];
        }

        public async Task<CatalogProductMatch> FindCatalogProduct(RolmarProduct product, CancellationToken ct,
            IReadOnlyCollection<string>? excludedIds = null, IReadOnlyCollection<string>? requiredParameters = null)
        {
            var mustHave = requiredParameters ?? [];

            var identifiers = ProductIdentifiers(product);

            // Bez własnego numeru katalogowego nie ma czym potwierdzić trafienia, a podpięcie
            // przypadkowego produktu psuje ofertę bardziej niż jego brak.
            if (identifiers.Count == 0)
                return CatalogProductMatch.None;

            await LoadSpecifications([product], ct);

            // Produkty, które Allegro odłączyło od oferty ("Produkt nie pasuje do oferty") - nie podpinamy ich ponownie.
            // Do tego produkty wykluczone przez wołającego (np. bieżący, bez kompletu parametrów obowiązkowych).
            var rejected = await _productRepository.GetRejectedAllegroIds(product.Id, ct);

            foreach (var excluded in excludedIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(excluded))
                    rejected.Add(excluded);
            }

            // Najpewniejszy kandydat ze wszystkich zapytań, nie pierwszy z brzegu. Ten sam EAN potrafią mieć dwa
            // produkty z katalogu - sam przewód 34821422U i zestaw przewodów z nim w środku - a kolejność wyników
            // Allegro się zmienia. Kończymy, gdy trafimy produkt z naszym EAN-em i numerem w "Numerze katalogowym części".
            var best = CatalogProductMatch.None;
            var ourNumbers = await OurNumbers(ct);

            foreach (var (phrase, gtin) in SearchQueries(product))
            {
                var match = await SearchAsync(phrase, gtin, identifiers, product, rejected, mustHave, ourNumbers, ct);

                if (match.ProductId != null && (best.ProductId == null || match.Rank > best.Rank))
                    best = match;

                if (best.ProductId != null && best.Rank >= SufficientRank(product))
                    break;
            }

            return best;
        }

        /// <summary>
        /// Zapytania do wyszukiwarki, od najbardziej precyzyjnego. EAN jest jednoznaczny, więc pytamy o niego
        /// trybem GTIN - bez dopasowań przybliżonych.
        /// </summary>
        private IEnumerable<(string Phrase, bool Gtin)> SearchQueries(RolmarProduct product)
        {
            if (IsGtin(product.Ean))
                yield return (product.Ean!, true);

            foreach (var phrase in SearchPhrases(product).Distinct(StringComparer.OrdinalIgnoreCase))
                yield return (phrase, false);
        }

        /// <summary>
        /// Frazy do wyszukania, od najbardziej precyzyjnej. Inter Cars identyfikuje towar własnym
        /// SKU ("F7F6D8"), którego w katalogu Allegro nie ma - szukamy po numerze katalogowym
        /// producenta i indeksie. Gąska i Rolmar mają numer katalogowy wprost w kodzie produktu.
        /// </summary>
        private IEnumerable<string> SearchPhrases(RolmarProduct product)
        {
            if (_service.Company == IntegrationCompany.InterCars)
            {
                var brand = (product.SupplierName ?? string.Empty).Trim();
                var numbers = new[] { product.Substitutes, product.CustomerCode }
                    .SelectMany(CatalogNumberVariants)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var number in numbers)
                {
                    if (brand.Length > 0)
                        yield return $"{brand} {number}";

                    yield return number;
                }

                yield break;
            }

            if (_service.Company == IntegrationCompany.Rolmar)
            {
                // Jak przy Inter Cars: marka + numer, potem sam numer. Bez szukania po nazwie -
                // trafiała w przypadkowe produkty o podobnym opisie.
                var brand = (product.SupplierName ?? string.Empty).Trim();

                foreach (var number in RolmarNumberVariants(product.Code))
                {
                    if (brand.Length > 0)
                        yield return $"{brand} {number}";

                    yield return number;
                }

                yield break;
            }

            if (!string.IsNullOrWhiteSpace(product.Code))
                yield return product.Code;

            if (!string.IsNullOrWhiteSpace(product.Name))
                yield return product.Name;
        }

        /// <summary>Przedrostek grupy towarowej w indeksie Rolmaru ("W-5036020600").</summary>
        private static readonly Regex RolmarPrefix = new(@"^[A-Za-z]{1,2}-(?=[^-]*\d)", RegexOptions.Compiled);

        /// <summary>
        /// Indeks Rolmaru i jego wariant bez przedrostka grupy. Przedrostek ("W-") dopisuje Rolmar -
        /// numer producenta, który zna katalog Allegro, to reszta indeksu.
        /// </summary>
        internal static IEnumerable<string> RolmarNumberVariants(string? code)
        {
            var value = (code ?? string.Empty).Trim();

            if (value.Length == 0)
                yield break;

            yield return value;

            var withoutPrefix = RolmarPrefix.Replace(value, string.Empty).Trim();

            if (!string.Equals(withoutPrefix, value, StringComparison.Ordinal) && IsUsableIdentifier(Normalize(withoutPrefix)))
                yield return withoutPrefix;
        }

        private async Task<CatalogProductMatch> SearchAsync(
            string phrase,
            bool gtin,
            IReadOnlySet<string> identifiers,
            RolmarProduct product,
            IReadOnlySet<string> rejected,
            IReadOnlyCollection<string> mustHave,
            IReadOnlyDictionary<string, int[]> ourNumbers,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(phrase))
                return CatalogProductMatch.None;

            var url = $"/sale/products?phrase={Uri.EscapeDataString(phrase)}" + (gtin ? "&mode=GTIN" : string.Empty);
            var result = await _apiClient.GetAsync<SearchProdustsResponse>(url, ct);

            var candidates = (result?.Products ?? []).Take(MaxCandidates)
                .Where(c => c.Id != null && c.Category?.Id != null)
                .Where(c => !RequiresCatalogImages || c.Images.Count > 0)
                .Where(c => !rejected.Contains(c.Id!))
                // Produkt z katalogu z numerem innego naszego towaru to ten towar, nawet gdy ma nasz EAN: "Szczypce zaciskowe
                // WMP133" miały w katalogu EAN szczypiec uniwersalnych WMP001 i weryfikacja przepięła na nie WMP001.
                .Where(c => OtherProductNumber(c, product, ourNumbers, _service.Company) == null)
                .ToList();

            // Kandydaci od najpewniejszego (MatchRank): nasz numer w "Numerze katalogowym części" przed samym EAN-em,
            // a ten przed numerem zamiennika czy oryginału. Przy równej sile decyduje kolejność Allegro.
            var own = OwnNumbers(product);
            var matched = candidates
                .Select((candidate, index) => (Candidate: candidate, Index: index))
                .Where(x => IsConfirmedMatch(x.Candidate, identifiers, product))
                .Select(x => (x.Candidate, x.Index, Rank: MatchRank(x.Candidate, identifiers, own, product)))
                .OrderByDescending(x => x.Rank)
                .ThenBy(x => x.Index)
                .ToList();

            foreach (var (candidate, _, rank) in matched)
            {
                // Allegro pozwala na jedną aktywną ofertę danego produktu z katalogu. Produkt podpięty już pod
                // inny nasz produkt (także innego dostawcy - oba sprzedajemy na tych samych kontach) blokował
                // aktywację drugiej oferty: "Przedmiot ... znajduje się już na liście Twoich aktywnych ofert".
                if (await _productRepository.IsAllegroIdTakenByOther(candidate.Id!, product.Id, ct))
                {
                    _logger.LogDebug("Allegro product {ProductId} matches {Code} but is already linked to another product.", candidate.Id, product.Code);
                    continue;
                }

                // Parametry produktu bierzemy wyłącznie z katalogu, więc produkt bez kompletu
                // obowiązkowych kończyłby się "Uzupełnij parametry obowiązkowe". Bierzemy pierwszy
                // kompletny, niekompletne pomijamy.
                if (_service.ProductParametersFromCatalog)
                {
                    var missing = await MissingRequiredParameters(candidate, ct);
                    missing.AddRange(MissingNamedParameters(candidate, mustHave));

                    if (missing.Count > 0)
                    {
                        _logger.LogDebug("Allegro product {ProductId} matches {Code} but lacks required parameters: {Missing}.",
                            candidate.Id, product.Code, string.Join(", ", missing));
                        continue;
                    }
                }

                return new CatalogProductMatch(candidate.Id, candidate.Category!.Id, candidate.Name) { Rank = rank };
            }

            if (result?.Products.Count > 0)
            {
                _logger.LogDebug(
                    "Allegro returned {Count} products for '{Phrase}' ({Code}), none with a matching catalog number.",
                    result.Products.Count, phrase, product.Code);
            }

            return CatalogProductMatch.None;
        }

        /// <summary>Jak długo trzymamy listę obowiązkowych parametrów kategorii (zmienia się rzadko).</summary>
        private static readonly TimeSpan RequiredParametersCacheTime = TimeSpan.FromHours(12);

        /// <summary>Po nieudanym pobraniu pytamy o kategorię ponownie dopiero po tym czasie.</summary>
        private static readonly TimeSpan FailedRequiredParametersRetry = TimeSpan.FromMinutes(10);

        private static readonly ConcurrentDictionary<string, (DateTime ExpiresAt, IReadOnlyList<CategoryParameterItem>? Parameters)> CategoryParametersCache = new();

        /// <summary>
        /// Obowiązkowe parametry produktu w kategorii kandydata, których kandydat nie ma uzupełnionych.
        /// Gdy listy parametrów kategorii nie da się pobrać, kandydata nie odrzucamy - ewentualny brak
        /// zgłosi Allegro przy wystawianiu, a serwis ofert podmieni wtedy produkt.
        /// </summary>
        private async Task<List<string>> MissingRequiredParameters(SearchProdustsResponse.Product candidate, CancellationToken ct)
        {
            var categoryId = candidate.Category?.Id;

            if (string.IsNullOrWhiteSpace(categoryId))
                return [];

            var parameters = await GetCategoryParameters(categoryId, ct);

            return parameters == null ? [] : MissingRequiredParameters(candidate, parameters);
        }

        /// <summary>Te z podanych nazw parametrów, których produkt z katalogu nie ma uzupełnionych.</summary>
        internal static IEnumerable<string> MissingNamedParameters(SearchProdustsResponse.Product candidate, IEnumerable<string> names)
        {
            var filled = candidate.Parameters
                .Where(HasValue)
                .Select(p => p.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return names.Where(name => !string.IsNullOrWhiteSpace(name) && !filled.Contains(name.Trim()));
        }

        /// <summary>Nazwy obowiązkowych parametrów, których produkt z katalogu nie ma uzupełnionych.</summary>
        internal static List<string> MissingRequiredParameters(SearchProdustsResponse.Product candidate, IEnumerable<CategoryParameterItem> required)
        {
            var filled = candidate.Parameters
                .Where(HasValue)
                .SelectMany(p => new[] { p.Id, p.Name })
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return required
                .Where(IsRequiredForCatalogProduct)
                .Where(p => !filled.Contains(p.Id ?? string.Empty) && !filled.Contains(p.Name ?? string.Empty))
                .Select(p => p.Name ?? p.Id ?? "-")
                .ToList();
        }

        /// <summary>
        /// Parametr, który musi mieć produkt z katalogu: wymagany dla produktu albo wymagany
        /// i opisujący produkt (takiego nie da się podać w sekcji oferty).
        /// </summary>
        internal static bool IsRequiredForCatalogProduct(CategoryParameterItem parameter) =>
            parameter.RequiredForProduct || (parameter.Required && parameter.Options?.DescribesProduct == true);

        private static bool HasValue(SearchProdustsResponse.Parameter parameter) =>
            (parameter.Values?.Any(v => !string.IsNullOrWhiteSpace(v)) ?? false)
            || (parameter.ValuesIds?.Any(v => !string.IsNullOrWhiteSpace(v)) ?? false)
            || parameter.RangeValue != null;

        public async Task<IReadOnlyList<CategoryParameterItem>?> GetCategoryParameters(string categoryId, CancellationToken ct)
        {
            if (CategoryParametersCache.TryGetValue(categoryId, out var cached) && DateTime.UtcNow < cached.ExpiresAt)
                return cached.Parameters;

            IReadOnlyList<CategoryParameterItem>? parameters = null;

            try
            {
                var response = await _apiClient.GetAsync<CategoryParametersResponse>($"/sale/categories/{categoryId}/parameters", ct);

                parameters = response?.Parameters?.ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Fetching parameters of category {CategoryId} failed - candidates are not checked for required parameters.", categoryId);
            }

            CategoryParametersCache[categoryId] = (
                DateTime.UtcNow + (parameters == null ? FailedRequiredParametersRetry : RequiredParametersCacheTime),
                parameters);

            return parameters;
        }

        /// <summary>
        /// Czy produkt z katalogu ma któryś z naszych numerów. Porównujemy po uproszczeniu zapisu,
        /// bo ten sam numer bywa pisany na kilka sposobów ("GE 60 ES-2RS /SKF/" i "GE60ES2RS-SKF").
        /// </summary>
        internal static bool Matches(SearchProdustsResponse.Product candidate, IReadOnlySet<string> identifiers, bool primaryOnly)
        {
            foreach (var parameter in candidate.Parameters)
            {
                if (!IsIdentifyingParameter(parameter.Name, primaryOnly))
                    continue;

                foreach (var value in parameter.Values ?? [])
                {
                    if (identifiers.Contains(Normalize(value)))
                        return true;
                }
            }

            if (primaryOnly)
                return false;

            // Numer katalogowy bardzo często siedzi w samej nazwie produktu - wtedy parametry
            // bywają puste, a trafienie i tak jest pewne. Sklejone sąsiednie słowa liczą się tylko
            // dla numeru charakterystycznego: krótki "KR10" trafiał w "Blaupunkt KR 10 WH" (radio).
            foreach (var (token, glued) in TokenizeName(candidate.Name))
            {
                if (identifiers.Contains(token) && (!glued || IsStrongIdentifier(token)))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Pełne trafienie: produkt z katalogu ma nasz numer, drugą przesłankę i nie ma sprzecznego EAN.
        /// Tymi samymi regułami sprawdzamy nowe dopasowania i istniejące powiązania.
        /// </summary>
        internal static bool IsConfirmedMatch(SearchProdustsResponse.Product candidate, IReadOnlySet<string> identifiers, RolmarProduct product) =>
            Matches(candidate, identifiers, primaryOnly: false)
            && Confirms(candidate, identifiers, product)
            && !HasConflictingEan(candidate, product)
            && !HasConflictingMeasures(product.Name, candidate.Name)
            && !HasConflictingSpecifications(candidate, product)
            && CatalogSetDetector.Conflict(candidate, product) == null;

        /// <summary>Produkt z katalogu ma tylko nasz EAN (żadnego innego) - najmocniejsze potwierdzenie, bo GTIN jest globalny.</summary>
        private const int EanRank = 8;

        /// <summary>Nasz EAN obok innych - katalog skleja czasem różne towary ("Szczypce Morsa" z EAN-em naszych szczypiec uniwersalnych i swoim).</summary>
        private const int SharedEanRank = 3;

        /// <summary>Nasz numer w "Numerze katalogowym części"/"Kodzie producenta".</summary>
        internal const int OwnCatalogNumberRank = 4;

        private const int NameNumberRank = 2;
        private const int RelatedNumberRank = 1;

        /// <summary>Produkt z katalogu podaje swój numer katalogowy i nie jest to żaden z naszych numerów.</summary>
        private const int ForeignCatalogNumberPenalty = -1;

        /// <summary>
        /// Siła potwierdzonego dopasowania - porządkuje kandydatów, gdy pasuje kilku. Najwięcej znaczy EAN (8), bo jest
        /// globalny: produkt Waryńskiego z naszym EAN-em i fabrycznym numerem "ZZ600073" w kategorii narzędzi to nasz
        /// towar, a nie gorszy kandydat niż czyjś duplikat z naszym indeksem "WMN038", ale bez EAN-u i w kategorii części.
        /// Dalej nasz numer w "Numerze katalogowym części" (4), numer jako słowo nazwy (2), numer zamiennika
        /// czy oryginału (1). Cudzy numer katalogowy odejmuje 1 - przy tym samym EAN-ie wygrywa produkt z naszym numerem
        /// (sam przewód 34821422U przed zestawem z numerem 34821422).
        /// </summary>
        internal static int MatchRank(SearchProdustsResponse.Product candidate, IReadOnlySet<string> identifiers,
            IReadOnlySet<string> ownNumbers, RolmarProduct product)
        {
            var rank = 0;
            var primary = NumberValues(candidate, PrimaryNumberParameters).ToList();

            if (primary.Any(ownNumbers.Contains))
                rank += OwnCatalogNumberRank;
            else if (primary.Any(identifiers.Contains))
                rank += RelatedNumberRank;
            else if (primary.Count > 0)
                rank += ForeignCatalogNumberPenalty;

            rank += EanMatch(candidate, product) switch
            {
                EanMatchKind.Exclusive => EanRank,
                EanMatchKind.Shared => SharedEanRank,
                _ => 0
            };

            if (TokenizeName(candidate.Name).Any(t => !t.Glued && ownNumbers.Contains(t.Token)))
                rank += NameNumberRank;

            if (NumberValues(candidate, SecondaryNumberParameters).Any(identifiers.Contains))
                rank += RelatedNumberRank;

            return rank;
        }

        /// <summary>
        /// Siła, przy której lepszego kandydata już nie będzie: nasz EAN (o ile go mamy) i nasz numer katalogowy.
        /// Wyszukiwanie kończy się na takim trafieniu, a weryfikacja nie szuka zamiennika dla takiego powiązania.
        /// </summary>
        internal static int SufficientRank(RolmarProduct product) =>
            ParameterFallbacks.IsValidGtin(Normalize(product.Ean)) ? EanRank + OwnCatalogNumberRank : OwnCatalogNumberRank;

        private enum EanMatchKind { None, Shared, Exclusive }

        /// <summary>Czy produkt z katalogu ma nasz EAN - jako jedyny czy obok innych kodów.</summary>
        private static EanMatchKind EanMatch(SearchProdustsResponse.Product candidate, RolmarProduct product)
        {
            var ours = Normalize(product.Ean);

            if (!ParameterFallbacks.IsValidGtin(ours))
                return EanMatchKind.None;

            var theirs = candidate.Parameters
                .Where(p => EanParameters.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                .SelectMany(p => p.Values ?? [])
                .Select(Normalize)
                .Where(ParameterFallbacks.IsValidGtin)
                .ToList();

            if (!theirs.Any(ean => GtinEquals(ean, ours)))
                return EanMatchKind.None;

            return theirs.All(ean => GtinEquals(ean, ours)) ? EanMatchKind.Exclusive : EanMatchKind.Shared;
        }

        /// <summary>
        /// Znormalizowane numery z podanych parametrów - cała wartość i jej części rozdzielone przecinkiem, średnikiem
        /// albo spacją ("34821422, 34821422U", "34821422U ORYGINAŁ").
        /// </summary>
        private static IEnumerable<string> NumberValues(SearchProdustsResponse.Product candidate, string[] parameterNames) =>
            candidate.Parameters
                .Where(p => parameterNames.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                .SelectMany(p => p.Values ?? [])
                .SelectMany(value => new[] { value }.Concat(value.Split([',', ';', '|', ' '], StringSplitOptions.RemoveEmptyEntries)))
                .Select(Normalize)
                .Where(value => value.Length > 0)
                .Distinct(StringComparer.Ordinal);

        private IReadOnlySet<string> OwnNumbers(RolmarProduct product) => OwnNumbers(product, _service.Company);

        /// <summary>
        /// Numer katalogowy innego naszego produktu, który podaje produkt z katalogu ("Numer katalogowy części",
        /// "Kod producenta"), albo <c>null</c>. Gdy wśród numerów jest też nasz, produkt z katalogu jest nasz.
        /// Katalog bywa błędny co do EAN-u (WMP133 z EAN-em WMP001), a numerem innego naszego towaru nie pomyli się nasz.
        /// </summary>
        internal static string? OtherProductNumber(SearchProdustsResponse.Product candidate, RolmarProduct product,
            IReadOnlyDictionary<string, int[]> ourNumbers, IntegrationCompany company)
        {
            if (ourNumbers.Count == 0)
                return null;

            var primary = NumberValues(candidate, PrimaryNumberParameters).ToList();
            var own = OwnNumbers(product, company);

            if (primary.Any(own.Contains))
                return null;

            return primary.FirstOrDefault(number => ourNumbers.TryGetValue(number, out var ids) && ids.Any(id => id != product.Id));
        }

        /// <summary>Mapa numer -> id naszych produktów z tymi numerami (<see cref="OwnNumbers(RolmarProduct, IntegrationCompany)"/>).</summary>
        internal static IReadOnlyDictionary<string, int[]> BuildOurNumbers(IEnumerable<RolmarProduct> products, IntegrationCompany company) =>
            products
                .SelectMany(p => OwnNumbers(p, company).Select(number => (Number: number, p.Id)))
                .GroupBy(x => x.Number, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Id).Distinct().ToArray(), StringComparer.Ordinal);

        private async Task<IReadOnlyDictionary<string, int[]>> OurNumbers(CancellationToken ct)
        {
            if (_ourNumbers != null)
                return _ourNumbers;

            await _ourNumbersGate.WaitAsync(ct);

            try
            {
                if (_ourNumbers == null)
                {
                    try
                    {
                        _ourNumbers = BuildOurNumbers(await _productRepository.GetProductNumbers(ct), _service.Company);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Bez listy numerów działamy jak dotąd - tylko w tym cyklu, kolejny spróbuje ponownie.
                        _logger.LogWarning(ex, "Loading our product numbers failed - catalog products are not checked for numbers of our other products.");
                        return new Dictionary<string, int[]>();
                    }
                }

                return _ourNumbers;
            }
            finally
            {
                _ourNumbersGate.Release();
            }
        }

        /// <summary>
        /// Numery katalogowe samego towaru (bez EAN-u i bez zamienników Gąski, które są numerami innych producentów).
        /// Ich trafienie w "Numer katalogowy części" to najmocniejsze potwierdzenie.
        /// </summary>
        internal static IReadOnlySet<string> OwnNumbers(RolmarProduct product, IntegrationCompany company)
        {
            IEnumerable<string?> values = company switch
            {
                IntegrationCompany.InterCars => CatalogNumberVariants(product.Substitutes).Concat(CatalogNumberVariants(product.CustomerCode)),
                IntegrationCompany.Rolmar => RolmarNumberVariants(product.Code),
                _ => [product.Code]
            };

            return values
                .Select(Normalize)
                .Where(IsUsableIdentifier)
                .ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>Najmniejsza część naszych słów, którą musi mieć nazwa produktu z katalogu przy powiązaniu bez numeru.</summary>
        private const double MinLinkNameOverlap = 0.35;

        /// <summary>
        /// Czy istniejące powiązanie jest wiarygodne. Łagodniej niż przy nowym dopasowaniu: stare powiązania
        /// są w większości poprawne, a odpięcie kończy ofertę. Odpinamy tylko przy dowodzie pomyłki - sprzeczny
        /// EAN albo wymiar (przedłużacz 5 m pod 3 m, kolanko 10 mm pod 12 mm) - albo gdy produkt z katalogu
        /// nie ma ani naszego numeru, ani nazwy choć trochę podobnej do naszej (odstraszacz KR10 pod radiem "KR 10 WH").
        /// </summary>
        internal static bool IsPlausibleLink(SearchProdustsResponse.Product candidate, IReadOnlySet<string> identifiers, RolmarProduct product) =>
            LinkProblem(candidate, identifiers, product) == null;

        /// <summary>Dlaczego powiązanie jest błędne (do logu i raportu) - <c>null</c>, gdy jest wiarygodne.</summary>
        internal static string? LinkProblem(SearchProdustsResponse.Product candidate, IReadOnlySet<string> identifiers, RolmarProduct product)
        {
            if (HasConflictingEan(candidate, product))
                return "inny EAN";

            if (HasConflictingMeasures(product.Name, candidate.Name))
                return "inny wymiar w nazwie";

            var specification = SpecificationConflict(candidate, product);

            if (specification != null)
                return $"inna specyfikacja: {specification}";

            var set = CatalogSetDetector.Conflict(candidate, product);

            if (set != null)
                return $"zestaw zamiast pojedynczej części ({set})";

            var plausible = IsConfirmedMatch(candidate, identifiers, product)
                            || MatchesCodeExactly(candidate, identifiers)
                            || NameOverlap(product.Name, candidate.Name) >= MinLinkNameOverlap;

            return plausible ? null : "brak naszego numeru i podobnej nazwy";
        }

        /// <summary>Nasz numer w parametrze identyfikującym albo jako osobne słowo nazwy - bez sklejania słów.</summary>
        internal static bool MatchesCodeExactly(SearchProdustsResponse.Product candidate, IReadOnlySet<string> identifiers) =>
            candidate.Parameters
                .Where(p => IsIdentifyingParameter(p.Name, primaryOnly: false))
                .SelectMany(p => p.Values ?? [])
                .Any(value => identifiers.Contains(Normalize(value)))
            || TokenizeName(candidate.Name).Any(t => !t.Glued && identifiers.Contains(t.Token));

        /// <summary>
        /// Wymiar w nazwie: liczba i jednostka jako osobne słowo ("5m", "10 mm", "1,2W"). Fragment kodu
        /// ("W-ROZ40L/3L") wymiarem nie jest.
        /// </summary>
        private static readonly Regex Measure = new(
            @"(?<![\p{L}\d/\-.])(\d+(?:[.,]\d+)?)\s*(mm|cm|m|kg|g|ml|l|w|v|ah|a|kw|bar|nm)(?![\p{L}\d/\-])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// Jednostki specyfikacji dostawcy, które porównujemy z produktem z katalogu: parametry elektryczne.
        /// Odróżniają warianty o tym samym numerze, a nawet EAN-ie - alternator EX-260000EX Rolmaru (14 V, 44 A)
        /// stał pod produktem z katalogu z naszym EAN-em i "70A" w opisie. Wymiarów i wagi nie porównujemy:
        /// opisy podają je w różnych układach ("30x62x16 mm", waga z opakowaniem) i myliłyby się z naszymi.
        /// </summary>
        private static readonly HashSet<string> ComparedSpecificationUnits = new(StringComparer.OrdinalIgnoreCase)
        {
            "a", "v", "w", "kw", "ah"
        };

        /// <summary>
        /// Specyfikacja dostawcy podaje wartość w jednostce, w której produkt z katalogu (nazwa, opis, parametry)
        /// podaje tylko inne wartości - to inny wariant towaru. Katalog bez tej jednostki niczego nie przesądza.
        /// </summary>
        internal static bool HasConflictingSpecifications(SearchProdustsResponse.Product candidate, RolmarProduct product) =>
            SpecificationConflict(candidate, product) != null;

        /// <summary>Opis sprzeczności ("nasze 44 A, w katalogu 70 A") albo <c>null</c>.</summary>
        internal static string? SpecificationConflict(SearchProdustsResponse.Product candidate, RolmarProduct product)
        {
            var mine = SpecificationMeasures(product.Specifications);

            if (mine.Count == 0)
                return null;

            var other = Measures(CatalogText(candidate));

            var conflicts = mine
                .Where(unit => other.TryGetValue(unit.Key, out var values) && !unit.Value.Overlaps(values))
                .Select(unit => $"nasze {Join(unit.Value, unit.Key)}, w katalogu {Join(other[unit.Key], unit.Key)}")
                .ToList();

            return conflicts.Count == 0 ? null : string.Join("; ", conflicts);

            static string Join(IEnumerable<decimal> values, string unit) =>
                string.Join("/", values.Order().Select(v => v.ToString("0.##", CultureInfo.InvariantCulture))) + " "
                + unit switch { "kw" => "kW", "ah" => "Ah", _ => unit.ToUpperInvariant() };
        }

        private static Dictionary<string, HashSet<decimal>> SpecificationMeasures(IEnumerable<ProductSpecification>? specifications)
        {
            var result = new Dictionary<string, HashSet<decimal>>(StringComparer.OrdinalIgnoreCase);

            foreach (var specification in specifications ?? [])
            {
                var unit = (specification.UnitName ?? string.Empty).Trim().ToLowerInvariant();

                if (!ComparedSpecificationUnits.Contains(unit)
                    || !decimal.TryParse((specification.Value ?? string.Empty).Trim().Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
                    continue;

                if (!result.TryGetValue(unit, out var values))
                    result[unit] = values = new HashSet<decimal>();

                values.Add(NormalizeMeasure(unit, value));
            }

            return result;
        }

        /// <summary>
        /// Instalacja 12 V ładuje się napięciem 14 V (24 V - 28 V) i opisy podają raz jedno, raz drugie
        /// ("Alternator 14V" i "Napięcie: 12V" to ten sam towar), więc liczymy je jako tę samą wartość.
        /// </summary>
        private static decimal NormalizeMeasure(string unit, decimal value) =>
            unit == "v" ? value switch { 14m => 12m, 28m => 24m, _ => value } : value;

        /// <summary>Nazwa, tekst opisu i parametry produktu z katalogu - wszystko, co może podawać wymiar.</summary>
        private static string CatalogText(SearchProdustsResponse.Product candidate)
        {
            var text = new StringBuilder(candidate.Name ?? string.Empty);

            foreach (var item in (candidate.Description?.Sections ?? []).SelectMany(s => s.Items))
            {
                if (string.IsNullOrWhiteSpace(item.Content))
                    continue;

                var plain = WebUtility.HtmlDecode(HtmlTag.Replace(item.Content, " ")).Replace(' ', ' ');
                text.Append(' ').Append(plain);
            }

            foreach (var parameter in candidate.Parameters)
            {
                var unit = parameter.Unit?.ToString();

                foreach (var value in parameter.Values ?? [])
                    text.Append(" ; ").Append(value).Append(' ').Append(unit);
            }

            return text.ToString();
        }

        private static readonly Regex HtmlTag = new(@"<[^>]*>", RegexOptions.Compiled);

        /// <summary>
        /// Obie nazwy podają wymiar w tej samej jednostce i żadna wartość się nie powtarza - to inny wariant
        /// towaru (przedłużacz 5 m i 3 m, kolanko 10 mm i 12 mm), choć reszta nazwy jest identyczna.
        /// </summary>
        internal static bool HasConflictingMeasures(string? ours, string? theirs)
        {
            var mine = Measures(ours);
            var other = Measures(theirs);

            return mine.Any(unit => other.TryGetValue(unit.Key, out var values) && !unit.Value.Overlaps(values));
        }

        private static Dictionary<string, HashSet<decimal>> Measures(string? name)
        {
            var result = new Dictionary<string, HashSet<decimal>>(StringComparer.OrdinalIgnoreCase);

            foreach (Match match in Measure.Matches(name ?? string.Empty))
            {
                if (!decimal.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
                    continue;

                var unit = match.Groups[2].Value.ToLowerInvariant();

                if (!result.TryGetValue(unit, out var values))
                    result[unit] = values = new HashSet<decimal>();

                values.Add(NormalizeMeasure(unit, value));
            }

            return result;
        }

        /// <summary>Słowa bez znaczenia dla porównania nazw (opakowanie, liczba sztuk, ogólniki).</summary>
        private static readonly HashSet<string> NameStopWords = new(StringComparer.Ordinal)
        {
            "sprzedawane", "szt", "sztuk", "kpl", "komplet", "zestaw", "oryginal", "oryginalny", "oryginalne",
            "czesc", "czesci", "element", "elementy", "pozostale", "inne", "uniwersalny", "uniwersalne", "nowy", "nowa"
        };

        /// <summary>Jaka część naszych słów (bez polskich znaków i ogólników) występuje w nazwie produktu z katalogu.</summary>
        internal static double NameOverlap(string? ours, string? theirs)
        {
            var mine = NameWords(ours);

            if (mine.Count == 0)
                return 0;

            var other = NameWords(theirs);

            return mine.Count(other.Contains) / (double)mine.Count;
        }

        private static HashSet<string> NameWords(string? name) =>
            Regex.Split(ParameterFallbacks.Key(name), @"[^\p{L}\d]+")
                .Where(word => word.Length >= 3 && word.Any(char.IsLetter) && !NameStopWords.Contains(word))
                .ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// Oba produkty mają poprawny EAN i żaden się nie zgadza - to różne towary, niezależnie od numerów.
        /// Produkt z katalogu bez EAN-u albo nasz bez EAN-u niczego nie przesądza.
        /// </summary>
        internal static bool HasConflictingEan(SearchProdustsResponse.Product candidate, RolmarProduct product)
        {
            var ours = Normalize(product.Ean);

            if (!ParameterFallbacks.IsValidGtin(ours))
                return false;

            var theirs = candidate.Parameters
                .Where(p => EanParameters.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                .SelectMany(p => p.Values ?? [])
                .Select(Normalize)
                .Where(ParameterFallbacks.IsValidGtin)
                .ToList();

            return theirs.Count > 0 && !theirs.Any(ean => GtinEquals(ean, ours));
        }

        /// <summary>EAN-13 i GTIN-14 tego samego towaru różnią się zerami wiodącymi.</summary>
        private static bool GtinEquals(string first, string second) =>
            first.TrimStart('0') == second.TrimStart('0');

        /// <summary>
        /// Druga, niezależna przesłanka trafienia - wymagana zawsze, gdy numer, po którym
        /// rozpoznaliśmy produkt, nie jest dość charakterystyczny (<see cref="IsStrongIdentifier"/>).
        /// Takie numery nie są w katalogu Allegro unikalne: "11119001" to u nas tarcza hamulcowa SRP,
        /// a w katalogu "Kod producenta" koralików szklanych JABLONEX; "279-V" to pierścień SBP
        /// i zarazem lakier do włosów. W obu przypadkach oferta trafiała pod zupełnie inny produkt.
        /// </summary>
        internal static bool Confirms(SearchProdustsResponse.Product candidate, IReadOnlySet<string> identifiers, RolmarProduct product)
        {
            if (MatchesOnStrongIdentifier(candidate, identifiers))
                return true;

            var brand = Normalize(product.SupplierName);

            if (brand.Length > 0)
            {
                foreach (var parameter in candidate.Parameters)
                {
                    if (!BrandParameters.Contains(parameter.Name, StringComparer.OrdinalIgnoreCase))
                        continue;

                    foreach (var value in parameter.Values ?? [])
                    {
                        if (Normalize(value) == brand)
                            return true;
                    }
                }

                // Nazwy produktów katalogowych dla części zwykle zawierają markę.
                if (Normalize(candidate.Name).Contains(brand, StringComparison.Ordinal))
                    return true;
            }

            // Druga możliwość: nazwy mówią o tym samym. "TULEJA ZAWIESZENIA VOLVO WOZIDŁO"
            // i nasze "Pozostałe elementy zawieszenia TUZ" dzielą "zawieszenia"; koraliki
            // szklane z tarczą hamulcową nie dzielą nic.
            return SharesMeaningfulWord(candidate.Name, product.Name);
        }

        /// <summary>Najkrótsze słowo, które coś znaczy. Krótsze ("do", "pod", "na") pasują do wszystkiego.</summary>
        private const int MinSharedWordLength = 6;

        /// <summary>
        /// Słowa dość długie, a mimo to nic nie mówiące o tym, czym jest towar. Nazwy kategorii
        /// Inter Cars składają się głównie z nich ("Pozostałe elementy zawieszenia"), więc bez tej
        /// listy "Zestaw do Volvo" potwierdzałby "Zestaw do CAT".
        /// </summary>
        private static readonly HashSet<string> GenericWords = new(StringComparer.Ordinal)
        {
            "ZESTAW", "ZESTAWY", "KOMPLET", "POZOSTAŁE", "POZOSTALE", "ELEMENT", "ELEMENTY",
            "CZĘŚCI", "CZESCI", "CZĘŚĆ", "CZESC", "AKCESORIA", "INNE", "UNIWERSALNY",
            "UNIWERSALNE", "ORYGINALNY", "ORYGINALNE", "PRODUKT", "TOWAR"
        };

        /// <summary>Czy obie nazwy mają wspólne słowo na tyle długie, żeby mówić o tym samym towarze.</summary>
        internal static bool SharesMeaningfulWord(string? first, string? second)
        {
            var words = MeaningfulWords(first);

            return words.Count > 0 && MeaningfulWords(second).Any(words.Contains);
        }

        private static HashSet<string> MeaningfulWords(string? name) =>
            (name ?? string.Empty)
                .Split([' ', ',', ';', '/', '\\', '(', ')', '-', '.'], StringSplitOptions.RemoveEmptyEntries)
                .Select(Normalize)
                .Where(word => word.Length >= MinSharedWordLength
                               && word.All(char.IsLetter)
                               && !GenericWords.Contains(word))
                .ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// Najkrótszy numer, który sam w sobie identyfikuje towar. Krótsze trafiają w katalogu
        /// Allegro w produkty z zupełnie innych branż - "279-V" to u nas pierścień, a w katalogu
        /// lakier do włosów.
        /// </summary>
        private const int StrongIdentifierLength = 6;

        /// <summary>
        /// Czy numer jest dość charakterystyczny, żeby samo jego trafienie potwierdzało produkt:
        /// dość długi i z literą. Same cyfry odpadają niezależnie od długości, bo numeryczne kody
        /// producenta powtarzają się między branżami.
        /// </summary>
        internal static bool IsStrongIdentifier(string identifier) =>
            identifier.Length >= StrongIdentifierLength && identifier.Any(char.IsLetter);

        /// <summary>Czy trafienie opiera się na numerze dość charakterystycznym, by wystarczył sam.</summary>
        internal static bool MatchesOnStrongIdentifier(SearchProdustsResponse.Product candidate, IReadOnlySet<string> identifiers)
        {
            foreach (var parameter in candidate.Parameters)
            {
                if (!IsIdentifyingParameter(parameter.Name, primaryOnly: false))
                    continue;

                foreach (var value in parameter.Values ?? [])
                {
                    var normalized = Normalize(value);

                    if (identifiers.Contains(normalized) && IsStrongIdentifier(normalized))
                        return true;
                }
            }

            foreach (var (token, _) in TokenizeName(candidate.Name))
            {
                if (identifiers.Contains(token) && IsStrongIdentifier(token))
                    return true;
            }

            return false;
        }

        private static bool IsIdentifyingParameter(string? name, bool primaryOnly)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            if (PrimaryNumberParameters.Contains(name, StringComparer.OrdinalIgnoreCase)
                || EanParameters.Contains(name, StringComparer.OrdinalIgnoreCase))
                return true;

            return !primaryOnly && SecondaryNumberParameters.Contains(name, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Nasze identyfikatory: numer katalogowy producenta i EAN. Kod Inter Cars celowo pomijamy -
        /// to identyfikator wewnętrzny dostawcy, którego katalog Allegro nie zna.
        /// </summary>
        private IReadOnlySet<string> ProductIdentifiers(RolmarProduct product) => ProductIdentifiers(product, _service.Company);

        internal static IReadOnlySet<string> ProductIdentifiers(RolmarProduct product, IntegrationCompany company)
        {
            var values = new List<string?> { product.Ean };

            if (company == IntegrationCompany.InterCars)
            {
                values.AddRange(CatalogNumberVariants(product.Substitutes));
                values.AddRange(CatalogNumberVariants(product.CustomerCode));
            }
            else if (company == IntegrationCompany.Rolmar)
            {
                // Tylko numer samego produktu. Zamienniki Rolmaru to numery oryginałów - trafienie
                // w nie podpinało część innego producenta, czyli inny produkt.
                values.AddRange(RolmarNumberVariants(product.Code));
            }
            else
            {
                values.Add(product.Code);
                values.AddRange((product.Substitutes ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries));
            }

            return values
                .Select(Normalize)
                .Where(IsUsableIdentifier)
                .ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>Krótsze ciągi to zwykle symbole typu "L" czy "24" - pasowałyby do wszystkiego.</summary>
        private const int MinIdentifierLength = 4;

        /// <summary>
        /// Numer złożony z samych cyfr musi być dłuższy: czterocyfrowe "480" trafia w katalogu
        /// Allegro w dziesiątki niezwiązanych produktów, a jedno takie trafienie podmieniło
        /// przenośnik na zacisk hamulca. Numery z literami rozróżniają same z siebie.
        /// </summary>
        private const int MinNumericIdentifierLength = 6;

        /// <summary>Czy numer jest na tyle charakterystyczny, żeby nim szukać i potwierdzać trafienie.</summary>
        internal static bool IsUsableIdentifier(string identifier) =>
            identifier.Length >= MinIdentifierLength
            && (identifier.Length >= MinNumericIdentifierLength || !identifier.All(char.IsDigit));

        /// <summary>Końcówka "-JD", "-CNH", "-MF" - znacznik marki dopisywany przez Inter Cars.</summary>
        private static readonly Regex BrandSuffix = new(@"-[A-Za-z]{2,4}$", RegexOptions.Compiled);

        /// <summary>
        /// Numer katalogowy i jego wariant bez znacznika marki. Inter Cars dopisuje do numerów
        /// oryginalnych skrót producenta ("L166731-JD"), którego katalog Allegro nie zna -
        /// z sufiksem wyszukiwarka nie zwraca nic, bez niego trafia w numer oryginału.
        /// </summary>
        private static IEnumerable<string> CatalogNumberVariants(string? number)
        {
            var value = (number ?? string.Empty).Trim();

            if (value.Length == 0)
                yield break;

            yield return value;

            var withoutSuffix = BrandSuffix.Replace(value, string.Empty).Trim();

            if (withoutSuffix.Length >= MinIdentifierLength && !string.Equals(withoutSuffix, value, StringComparison.Ordinal))
                yield return withoutSuffix;
        }

        /// <summary>
        /// Czy wartość wygląda na kod kreskowy (EAN-8, UPC, EAN-13, GTIN-14). Inter Cars wpisuje
        /// w to pole także numery katalogowe - szukanie ich trybem GTIN to zmarnowane zapytanie.
        /// </summary>
        private static bool IsGtin(string? value)
        {
            var digits = Normalize(value);

            return digits.Length is 8 or 12 or 13 or 14 && digits.All(char.IsDigit);
        }

        /// <summary>Ile kolejnych słów nazwy sklejać, szukając w niej numeru katalogowego.</summary>
        private const int MaxNameTokenGroup = 4;

        /// <summary>
        /// Fragmenty nazwy produktu, które mogą być numerem katalogowym. Numery oryginalne bywają
        /// pisane ze spacjami ("1J0 612 041GD"), więc oprócz pojedynczych słów sprawdzamy też
        /// sklejenia sąsiednich. Sklejamy wyłącznie całe słowa - dzięki temu nasz "L166731" nie
        /// pasuje do cudzego "640L166731", czyli innego numeru.
        /// </summary>
        private static IEnumerable<(string Token, bool Glued)> TokenizeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                yield break;

            var words = name
                .Split([' ', ',', ';', '/', '\\', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
                .Select(Normalize)
                .Where(word => word.Length > 0)
                .ToList();

            for (var start = 0; start < words.Count; start++)
            {
                var token = string.Empty;

                for (var length = 0; length < MaxNameTokenGroup && start + length < words.Count; length++)
                {
                    token += words[start + length];

                    if (token.Length >= MinIdentifierLength && token.Any(char.IsDigit))
                        yield return (token, length > 0);
                }
            }
        }

        /// <summary>Zostawia same litery i cyfry, wielkimi literami - spacje, kropki i myślniki nic nie znaczą.</summary>
        internal static string Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var builder = new StringBuilder(value.Length);

            foreach (var character in value)
            {
                if (char.IsLetterOrDigit(character))
                    builder.Append(char.ToUpperInvariant(character));
            }

            return builder.ToString();
        }
    }
}
