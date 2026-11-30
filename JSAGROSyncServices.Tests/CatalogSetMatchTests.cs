using JSAGROSyncServices.Contracts.Data.Enums;
using JSAGROSyncServices.Contracts.DTOs.Allegro;
using JSAGROSyncServices.Contracts.Interfaces;
using JSAGROSyncServices.Contracts.Models;
using JSAGROSyncServices.Contracts.Settings;
using JSAGROSyncServices.Infrastructure.Services;
using JSAGROSyncServices.Products.Configuration;
using JSAGROSyncServices.Products.Helpers;
using JSAGROSyncServices.Products.Services.Allegro;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Xunit;

namespace JSAGROSyncServices.Tests
{
    /// <summary>
    /// Przewód pompy wody 34821422U (Rolmar, EAN 5902287094091) stał pod produktem z katalogu, który był zestawem
    /// przewodów: nazwa i parametry jak sam przewód (EAN, 34821422U w "Numerze katalogowym oryginału"), ale zdjęcie
    /// i opis - "Zestaw przewodów układu chłodzenia C-360 3p" z czterema przewodami i ośmioma opaskami. Allegro zwraca
    /// na ten EAN dwa produkty i ich kolejność się zmienia, a wyszukiwanie brało pierwszy. Ponowna weryfikacja
    /// zestawu nie odpinała, bo numery i EAN się zgadzały.
    /// </summary>
    public class CatalogSetMatchTests
    {
        private const string Ean = "5902287094091";
        private const string SingleId = "62c5f9b3-2e25-4d39-bde1-506367a7de66";
        private const string SetId = "1db990c3-ff87-4acf-a228-7fc015196a2d";

        private static RolmarProduct Hose() => new()
        {
            Id = 37109,
            Code = "34821422U",
            Name = "Przewód gumowy pompy wody zbrojony płótnem MF3 C-360 3P ORYGINAŁ URSUS",
            Ean = Ean,
            SupplierName = "URSUS",
            Unit = "szt",
            Description = "Poprzez zastosowanie najwyższej jakości mieszanek gum przewody ORYGINALNE URSUS są odporne na płyny chłodnicze.",
            Specifications = []
        };

        private static SearchProdustsResponse.Product Catalog(string id, string name, string? html, params (string Parameter, string Value)[] parameters) => new()
        {
            Id = id,
            Name = name,
            Category = new SearchProdustsResponse.Category { Id = "252206" },
            Images = [new SearchProdustsResponse.Image { Url = "https://a.allegroimg.com/original/0/" + id }],
            Description = html == null ? null : new SearchProdustsResponse.Description
            {
                Sections = [new SearchProdustsResponse.Section { Items = [new SearchProdustsResponse.Item { Type = "TEXT", Content = html }] }]
            },
            Parameters = parameters.Select(p => new SearchProdustsResponse.Parameter { Name = p.Parameter, Values = [p.Value] }).ToList()
        };

        /// <summary>Produkt z katalogu dokładnie w tej postaci, w jakiej stał pod naszym przewodem.</summary>
        private static SearchProdustsResponse.Product HoseSet(bool withSetDescription = true) => Catalog(SetId,
            "Przewód gumowy pompy wody zbrojony płótnem MF3 C-360 3P ORYGINAŁ URSUS",
            withSetDescription
                ? "<h1>Zestaw przewodów układu chłodzenia C-360 3p</h1> <p>Numer MIZAR:<b>&nbsp;63371</b></p>"
                  + "<h2>Wysokiej jakości oryginalny zestaw przewodów układu chłodzenia</h2> <h2>W skład zestawu wchodzi:</h2>"
                  + "<ul><li>Przewód&nbsp;kolano zbrojony 34821422</li><li>Przewód &nbsp;sztucer zbrojony 0202016</li>"
                  + "<li>Przewód&nbsp;chłodnicy górny 50913060</li><li>Przewód chłodnicy dolny 50913050</li><li>Opaska zaciskowa&nbsp;8 sztuk</li></ul>"
                : "<p>Oryginalny przewód URSUS.</p>",
            ("Numer katalogowy części", "34821422"),
            ("EAN (GTIN)", Ean),
            ("Numer katalogowy oryginału", "34821422U"));

        private static SearchProdustsResponse.Product SingleHose() => Catalog(SingleId,
            "Przewód gumowy pompy wody zbrojony płótnem MF3 C-360 3P URSUS 34821422U",
            "<p>PRZEWÓD ELASTYCZNY POMPY WODY ZBROJONY PŁÓTNEM MF3 ORYGINAŁ URSUS 34821422</p><p>Numer porównawczy produktu: 34821422U</p>",
            ("Numer katalogowy części", "34821422U"),
            ("Producent części", "Ursus"),
            ("EAN (GTIN)", Ean),
            ("Numer katalogowy oryginału", "34821422U"));

        private static IReadOnlySet<string> Identifiers(RolmarProduct product) =>
            AllegroProductService.ProductIdentifiers(product, IntegrationCompany.Rolmar);

        // ------------------------------------------------------------ zestaw zamiast pojedynczej części

        [Fact]
        public void The_hose_set_is_rejected_for_a_single_hose()
        {
            var product = Hose();

            Assert.False(AllegroProductService.IsConfirmedMatch(HoseSet(), Identifiers(product), product));
            Assert.StartsWith("zestaw zamiast pojedynczej części", AllegroProductService.LinkProblem(HoseSet(), Identifiers(product), product));
        }

        [Fact]
        public void The_single_hose_is_accepted()
        {
            var product = Hose();

            Assert.True(AllegroProductService.IsConfirmedMatch(SingleHose(), Identifiers(product), product));
            Assert.Null(AllegroProductService.LinkProblem(SingleHose(), Identifiers(product), product));
        }

        [Theory]
        [InlineData("Zestaw przewodów układu chłodzenia C-360 3P", "szt")]
        [InlineData("Przewody układu chłodzenia C-360 3P", "kpl")]
        [InlineData("Przewody układu chłodzenia C-360 3P", "kpl.")]
        [InlineData("Uszczelki silnika C-360 KPL", "szt")]
        public void A_set_of_ours_may_stand_under_a_catalog_set(string name, string unit)
        {
            var product = Hose();
            product.Name = name;
            product.Unit = unit;

            Assert.Null(CatalogSetDetector.Conflict(HoseSet(), product));
        }

        [Fact]
        public void Our_description_listing_the_contents_makes_ours_a_set()
        {
            var product = Hose();
            product.Name = "Uszczelki głowicy C-360";
            product.Description = "W skład zestawu wchodzi: uszczelka pod głowicę, uszczelka pokrywy zaworów.";

            Assert.Null(CatalogSetDetector.Conflict(HoseSet(), product));
        }

        [Theory]
        [InlineData("Komplet uszczelek pokrywy zaworów C-360", null)]
        [InlineData("Zestaw naprawczy pompy wody MF3", null)]
        [InlineData("Uszczelka pokrywy zaworów KPL. C-360", null)]
        [InlineData("Pompa wody C-360", "<h2>Komplet uszczelek</h2><p>do pompy</p>")]
        [InlineData("Pompa wody C-360", "<p>Zestaw zawiera: pompę, uszczelkę, 4 śruby.</p>")]
        [InlineData("Pompa wody C-360", "<p>ZAWARTOŚĆ ZESTAWU: pompa, uszczelka</p>")]
        [InlineData("Pompa wody C-360", "<p>Elementy&nbsp;kompletu: pompa i uszczelka</p>")]
        public void Catalog_sets_are_recognised(string name, string? html)
        {
            Assert.NotNull(CatalogSetDetector.SetEvidence(Catalog("x", name, html)));
        }

        [Theory]
        [InlineData("Kompletna pompa wody C-360", null)]
        [InlineData("Pompa wody C-360 kompletna", "<p>Pompa kompletna, gotowa do montażu.</p>")]
        [InlineData("Przewód paliwowy", "<p>W zestawie ze śrubą mocującą.</p>")]
        [InlineData("Przewód paliwowy", "<p>Pasuje do zestawów naprawczych Ursus.</p><h2>Zastosowanie</h2>")]
        [InlineData("Przewód paliwowy", "<h2>Opis</h2><p>Kompletny przewód, sprzedawany pojedynczo.</p>")]
        [InlineData("Filtr oleju Zestawowski 123", null)]
        public void Single_parts_are_not_taken_for_sets(string name, string? html)
        {
            Assert.Null(CatalogSetDetector.SetEvidence(Catalog("x", name, html)));
        }

        // ------------------------------------------------------------ siła dopasowania

        [Fact]
        public void Own_catalog_number_outranks_a_shared_ean()
        {
            var product = Hose();
            var identifiers = Identifiers(product);
            var own = AllegroProductService.OwnNumbers(product, IntegrationCompany.Rolmar);

            var single = AllegroProductService.MatchRank(SingleHose(), identifiers, own, product);
            var set = AllegroProductService.MatchRank(HoseSet(withSetDescription: false), identifiers, own, product);

            Assert.True(single >= AllegroProductService.SufficientRank(product));
            Assert.True(set < AllegroProductService.SufficientRank(product));
            Assert.True(single > set);
        }

        // ------------------------------------------------------------ zamiany z produkcji (Rolmar, Waryński, 26.11)

        private static RolmarProduct Waryński(string code, string name, string ean) => new()
        {
            Id = 2, Code = code, Name = name, Ean = ean, SupplierName = "WARYŃSKI ORIGIN", Unit = "szt", Specifications = []
        };

        private static int Rank(SearchProdustsResponse.Product candidate, RolmarProduct product) =>
            AllegroProductService.MatchRank(candidate, Identifiers(product), AllegroProductService.OwnNumbers(product, IntegrationCompany.Rolmar), product);

        [Fact]
        public void A_catalog_product_with_our_ean_beats_a_duplicate_with_our_index_but_no_ean()
        {
            // Stał pod produktem Waryńskiego z naszym EAN-em i fabrycznym numerem ZZ600073 (kategoria narzędzi). Weryfikacja
            // przepięła go na duplikat z indeksem WMN038, bez EAN-u, w kategorii części - to pogorszenie, nie poprawka.
            var product = Waryński("WMN038", "Nasadka sześciokątna 1/2\". 10 mm. długa. CrV50BV30. DIN 3124. Waryński", "5902287152098");
            var factory = Catalog("a", "Waryński ZZ600073", null, ("Marka", "Waryński"), ("EAN (GTIN)", "5902287152098"), ("Kod producenta", "ZZ600073"));
            var duplicate = Catalog("b", "Nasadka sześciokątna 12\". 10 mm. długa. CrV50BV30. DIN 3124. Waryński", null,
                ("Producent części", "Waryński"), ("Numer katalogowy części", "WMN038"), ("Marka maszyny", "Inna"));

            Assert.True(Rank(factory, product) > Rank(duplicate, product));
        }

        [Fact]
        public void A_catalog_product_with_our_ean_and_index_beats_one_with_the_ean_only()
        {
            var product = Waryński("WMU046", "Nasadka udarowa sześciokątna długa 1/2\". 28 mm. CrMo. DIN 3129. Waryński", "5902287153224");
            var factory = Catalog("a", product.Name, null, ("Marka", "Waryński"), ("EAN (GTIN)", "5902287153224"), ("Kod producenta", "ZZ600330"));
            var ours = Catalog("b", "Nasadka udarowa długa 1/2\" 28 mm Waryński", null, ("Marka", "Waryński"), ("EAN (GTIN)", "5902287153224"), ("Kod producenta", "WMU046"));

            Assert.True(Rank(ours, product) > Rank(factory, product));
            Assert.True(Rank(ours, product) >= AllegroProductService.SufficientRank(product));
        }

        [Fact]
        public void A_catalog_product_sharing_our_ean_with_another_loses_to_our_index()
        {
            // "Szczypce zaciskowe Morsa" miały dwa EAN-y (nasz i swój) i numer WMH107 - pod nimi stały szczypce uniwersalne WMP001.
            var product = Waryński("WMP001", "Szczypce uniwersalne 160 mm Waryński", "5902287152272");
            var morsa = Catalog("a", "Szczypce zaciskowe Morsa 10\" wygięte Waryński", null,
                ("Marka", "Waryński"), ("Kod producenta", "WMH107"));
            morsa.Parameters.Add(new SearchProdustsResponse.Parameter { Name = "EAN (GTIN)", Values = ["5902287152272", "5902287203912"] });
            var ours = Catalog("b", "Szczypce uniwersalne 160 mm Waryński, WMP001", null,
                ("Producent części", "Waryński"), ("Numer katalogowy części", "WMP001"));

            Assert.True(Rank(ours, product) > Rank(morsa, product));
        }

        [Fact]
        public async Task Verification_keeps_a_link_on_our_ean_when_the_alternative_has_only_our_index()
        {
            var product = Waryński("WMN138", "Przegub uniwersalny 3/8\", Waryński", "5902287151800");
            var current = Catalog("6a6bfd6a-0000-0000-0000-000000000001", "Przegub uniwersalny 3/8\", Waryński", null,
                ("Marka", "Waryński"), ("EAN (GTIN)", "5902287151800"), ("Kod producenta", "ZZ600424"));
            var duplicate = Catalog("7e3f8d34-0000-0000-0000-000000000002", "Przegub uniwersalny 38\", Waryński", null,
                ("Producent części", "Waryński"), ("Numer katalogowy części", "WMN138"), ("Marka maszyny", "Inna"));
            product.AllegroId = current.Id;

            var api = new FakeAllegro()
                .WithSearch("phrase=5902287151800&mode=GTIN", [current])
                .WithSearch("phrase=WARY%C5%83SKI%20ORIGIN%20WMN138", [duplicate])
                .WithSearch("phrase=WMN138", [duplicate]);

            var check = await api.Service().CheckLink(product, current, CancellationToken.None);

            Assert.Null(check.Problem);
        }

        [Fact]
        public void A_value_listing_several_numbers_still_counts_as_ours()
        {
            var product = Hose();
            var candidate = Catalog("x", "Przewód pompy wody", null, ("Numer katalogowy części", "34821422, 34821422U"));

            Assert.True(AllegroProductService.MatchRank(candidate, Identifiers(product), AllegroProductService.OwnNumbers(product, IntegrationCompany.Rolmar), product)
                        >= AllegroProductService.OwnCatalogNumberRank);
        }

        // ------------------------------------------------------------ wyszukiwanie i weryfikacja na atrapie API

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Search_takes_the_single_hose_whatever_order_allegro_returns(bool setFirst)
        {
            // Bez opisu zestawu - o wyborze ma zdecydować sama siła dopasowania, nie wykrywanie zestawu.
            var results = setFirst ? new[] { HoseSet(withSetDescription: false), SingleHose() } : new[] { SingleHose(), HoseSet(withSetDescription: false) };
            var api = new FakeAllegro().WithSearch($"phrase={Ean}&mode=GTIN", results);

            var found = await api.Service().FindCatalogProduct(Hose(), CancellationToken.None);

            Assert.Equal(SingleId, found.ProductId);
        }

        [Fact]
        public async Task Search_does_not_stop_at_a_weak_ean_match_when_the_number_finds_ours()
        {
            var api = new FakeAllegro()
                .WithSearch($"phrase={Ean}&mode=GTIN", [HoseSet(withSetDescription: false)])
                .WithSearch("phrase=URSUS%2034821422U", [SingleHose()]);

            var found = await api.Service().FindCatalogProduct(Hose(), CancellationToken.None);

            Assert.Equal(SingleId, found.ProductId);
        }

        [Fact]
        public async Task Search_stops_after_finding_our_catalog_number()
        {
            var api = new FakeAllegro().WithSearch($"phrase={Ean}&mode=GTIN", [SingleHose()]);

            await api.Service().FindCatalogProduct(Hose(), CancellationToken.None);

            Assert.Single(api.Requests, r => r.Contains("/sale/products?"));
        }

        [Fact]
        public async Task Verification_unlinks_the_set()
        {
            var product = Hose();
            product.AllegroId = SetId;
            var api = new FakeAllegro().WithSearch($"phrase={Ean}&mode=GTIN", [HoseSet(), SingleHose()]);

            var check = await api.Service().CheckLink(product, HoseSet(), CancellationToken.None);

            Assert.StartsWith("zestaw zamiast pojedynczej części", check.Problem);
        }

        [Fact]
        public async Task Verification_replaces_a_weak_link_when_the_catalog_has_our_product()
        {
            var product = Hose();
            product.AllegroId = SetId;
            var api = new FakeAllegro().WithSearch($"phrase={Ean}&mode=GTIN", [HoseSet(withSetDescription: false), SingleHose()]);

            var check = await api.Service().CheckLink(product, HoseSet(withSetDescription: false), CancellationToken.None);

            Assert.NotNull(check.Problem);
            Assert.Equal(SingleId, check.Replacement?.ProductId);
        }

        [Fact]
        public async Task Verification_of_a_link_on_our_catalog_number_does_not_search()
        {
            var product = Hose();
            product.AllegroId = SingleId;
            var api = new FakeAllegro();

            var check = await api.Service().CheckLink(product, SingleHose(), CancellationToken.None);

            Assert.Null(check.Problem);
            Assert.DoesNotContain(api.Requests, r => r.Contains("/sale/products?"));
        }

        [Fact]
        public async Task Verification_keeps_a_weak_link_when_nothing_better_exists()
        {
            var product = Hose();
            product.AllegroId = SetId;
            var api = new FakeAllegro().WithSearch($"phrase={Ean}&mode=GTIN", [HoseSet(withSetDescription: false)]);

            var check = await api.Service().CheckLink(product, HoseSet(withSetDescription: false), CancellationToken.None);

            Assert.Null(check.Problem);
        }

        // ------------------------------------------------------------ numer innego naszego produktu (26.11)

        private static readonly RolmarProduct Wmp001 = Waryński("WMP001", "Szczypce uniwersalne 160 mm Waryński", "5902287152272");
        private static readonly RolmarProduct Wmp133 = new() { Id = 655, Code = "WMP133", Name = "Szczypce zaciskowe Waryński", Ean = "5902287201574" };
        private static readonly RolmarProduct Wmh107 = new() { Id = 713, Code = "WMH107", Name = "Szczypce zaciskowe (Morsa) 10\" Waryński", Ean = "5902287203912" };

        /// <summary>W katalogu "Szczypce zaciskowe WMP133" mają EAN naszych szczypiec uniwersalnych WMP001.</summary>
        private static SearchProdustsResponse.Product Wmp133WithOurEan() => Catalog("75950d0a-46f7-4d59-a7ca-b01937cbe867",
            "Szczypce zaciskowe Waryński WMP133", null,
            ("Marka", "Waryński"), ("Kod producenta", "WMP133"), ("EAN (GTIN)", "5902287152272"));

        private static SearchProdustsResponse.Product Wmp001Catalog() => Catalog("850e5d7c-d32e-4406-9b0a-279ba9f2de35",
            "Szczypce uniwersalne 160 mm Waryński, WMP001", null,
            ("Producent części", "Waryński"), ("Numer katalogowy części", "WMP001"));

        private static IReadOnlyDictionary<string, int[]> Numbers(params RolmarProduct[] products) =>
            AllegroProductService.BuildOurNumbers(products, IntegrationCompany.Rolmar);

        [Fact]
        public void A_catalog_product_numbered_as_another_of_ours_is_that_product()
        {
            var numbers = Numbers(Wmp001, Wmp133, Wmh107);

            Assert.Equal("WMP133", AllegroProductService.OtherProductNumber(Wmp133WithOurEan(), Wmp001, numbers, IntegrationCompany.Rolmar));
            Assert.Null(AllegroProductService.OtherProductNumber(Wmp001Catalog(), Wmp001, numbers, IntegrationCompany.Rolmar));
        }

        [Fact]
        public void A_foreign_number_that_is_not_ours_is_no_conflict()
        {
            // Fabryczny numer Waryńskiego ZZ600073 przy naszym EAN-ie - to nasz towar (WMN038).
            var product = Waryński("WMN038", "Nasadka sześciokątna 1/2\". 10 mm. długa", "5902287152098");
            var factory = Catalog("a", "Waryński ZZ600073", null, ("Kod producenta", "ZZ600073"), ("EAN (GTIN)", "5902287152098"));

            Assert.Null(AllegroProductService.OtherProductNumber(factory, product, Numbers(product, Wmp001, Wmp133), IntegrationCompany.Rolmar));
        }

        [Fact]
        public void Our_own_number_next_to_another_keeps_the_product_ours()
        {
            var both = Catalog("x", "Szczypce Waryński", null, ("Kod producenta", "WMP001, WMP133"));

            Assert.Null(AllegroProductService.OtherProductNumber(both, Wmp001, Numbers(Wmp001, Wmp133), IntegrationCompany.Rolmar));
        }

        [Fact]
        public async Task Search_skips_a_catalog_product_of_another_of_ours_despite_our_ean()
        {
            var api = new FakeAllegro { OurProducts = [Wmp001, Wmp133, Wmh107] }
                .WithSearch("phrase=5902287152272&mode=GTIN", [Wmp133WithOurEan()])
                .WithSearch("phrase=WARY%C5%83SKI%20ORIGIN%20WMP001", [Wmp001Catalog()]);

            var found = await api.Service().FindCatalogProduct(Wmp001, CancellationToken.None);

            Assert.Equal("850e5d7c-d32e-4406-9b0a-279ba9f2de35", found.ProductId);
        }

        [Fact]
        public async Task Verification_unlinks_a_catalog_product_of_another_of_ours()
        {
            var product = Waryński("WMP001", "Szczypce uniwersalne 160 mm Waryński", "5902287152272");
            product.Id = 1;
            product.AllegroId = "75950d0a-46f7-4d59-a7ca-b01937cbe867";
            var api = new FakeAllegro { OurProducts = [product, Wmp133, Wmh107] };

            var check = await api.Service().CheckLink(product, Wmp133WithOurEan(), CancellationToken.None);

            Assert.Equal("numer katalogowy innego naszego produktu (WMP133)", check.Problem);
        }

        // ------------------------------------------------------------ atrapa Allegro i repozytorium

        private sealed class FakeAllegro : HttpMessageHandler
        {
            private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            private readonly Dictionary<string, SearchProdustsResponse.Product[]> _searches = new(StringComparer.Ordinal);
            public ConcurrentQueue<string> Requests { get; } = new();

            public FakeAllegro WithSearch(string query, SearchProdustsResponse.Product[] products)
            {
                _searches["/sale/products?" + query] = products;
                return this;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.Method != HttpMethod.Get)
                    throw new InvalidOperationException("Only GET is expected.");

                var path = request.RequestUri!.PathAndQuery;
                Requests.Enqueue(path);

                object body = path.StartsWith("/sale/categories/", StringComparison.Ordinal)
                    ? new { parameters = Array.Empty<object>() }
                    : new SearchProdustsResponse { Products = _searches.TryGetValue(path, out var products) ? products.ToList() : [] };

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json")
                });
            }

            public IReadOnlyList<RolmarProduct> OurProducts { get; set; } = [];

            public AllegroProductService Service()
            {
                var http = new HttpClient(this) { BaseAddress = new Uri("https://api.allegro.pl.test") };
                var auth = new AllegroAuthService(NullLogger<AllegroAuthService>.Instance,
                    Microsoft.Extensions.Options.Options.Create(new AllegroApiCredentials { AllowTokenRefresh = false }), new Tokens(), http);
                var api = new AllegroApiClient(NullLogger<AllegroApiClient>.Instance, auth, http);

                return new AllegroProductService(NullLogger<AllegroProductService>.Instance, api, Stub<IProductRepository>.Create(OurProducts),
                    Stub<IOfferFactory>.Create(), new ServiceContext
                    {
                        Account = AllegroAccount.JSAGRO,
                        Company = IntegrationCompany.Rolmar,
                        WindowsServiceName = "test",
                        MailSender = "test"
                    });
            }
        }

        private sealed class Tokens : ITokenRepository
        {
            public Task<TokenDto?> GetTokensAsync() => Task.FromResult<TokenDto?>(new TokenDto { AccessToken = "test", ExpiryDateUtc = DateTime.UtcNow.AddDays(1) });
            public Task SaveTokensAsync(TokenDto tokens) => Task.CompletedTask;
            public Task ClearAsync() => Task.CompletedTask;
        }

        /// <summary>Repozytorium bez odrzuconych i zajętych produktów, fabryka ofert z własnymi zdjęciami.</summary>
        public class Stub<T> : DispatchProxy where T : class
        {
            private IReadOnlyList<RolmarProduct> _numbers = [];

            public static T Create(IReadOnlyList<RolmarProduct>? numbers = null)
            {
                var proxy = DispatchProxy.Create<T, Stub<T>>();
                ((Stub<T>)(object)proxy)._numbers = numbers ?? [];
                return proxy;
            }

            protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
            {
                "GetRejectedAllegroIds" => Task.FromResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase)),
                "IsAllegroIdTakenByOther" => Task.FromResult(false),
                "GetSpecifications" => Task.FromResult(new Dictionary<int, List<ProductSpecification>>()),
                "GetProductNumbers" => Task.FromResult(_numbers),
                "get_UsesOwnImages" => true,
                "get_RequiresCatalogProduct" => true,
                _ => throw new NotSupportedException(method.Name)
            };
        }
    }
}
