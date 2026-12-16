using Allegro.JSAGRO.InPost.ProductsService.Services;
using Allegro.JSAGRO.InPost.ProductsService.DTOs;
using Allegro.JSAGRO.InPost.ProductsService.Mappers;
using Allegro.JSAGRO.InPost.ProductsService.Models;
using Allegro.JSAGRO.InPost.ProductsService.Settings;
using JSAGROSyncServices.Contracts.Data.Enums;
using JSAGROSyncServices.Contracts.Models;
using JSAGROSyncServices.Products.Settings;
using Xunit;

namespace JSAGROSyncServices.Tests
{
    public class InPostOfferBuilderTests
    {
        private const string TractorCategory = "baae6bf8-5043-5568-84c4-e0b3bd2abfd7";

        private static InPostPriceSettings Prices(decimal shipping = 8.99m, decimal commission = 0m) => new()
        {
            MarginRanges =
            [
                new MarginRange { Min = 0, Max = 50, Margin = 15 },
                new MarginRange { Min = 50.01m, Max = 99.99m, Margin = 15 },
                new MarginRange { Min = 100, Max = 999999, Margin = 5 }
            ],
            ShippingCostGross = shipping,
            CommissionPercent = commission,
            BulkyDeliveryPriceNet = 15,
            CustomDeliveryPriceNet = 244,
            OversizeSurcharge = 22,
            OversizeThresholdCm = 150,
            VatRate = 23
        };

        private static InPostOfferSettings OfferSettings() => new()
        {
            BrandRules =
            [
                new BrandRule { Keyword = "Waryński", Brand = "Waryński" },
                new BrandRule { Keyword = "URSUS", Brand = "URSUS" }
            ],
            ReturnPolicy = "Zwrot 14 dni",
            ComplaintPolicy = "Reklamacja 1 rok"
        };

        private static InPostOfferBuilder Builder(InPostPriceSettings? prices = null) => new(
            new Allegro.JSAGRO.InPost.ProductsService.Settings.AppSettings
            {
                MinProductStock = 2,
                DeliveryPriceLists =
                [
                    new DeliveryPriceListSettings { Name = "Mały Asortyment Rolmar", IntegrationCompany = IntegrationCompany.Rolmar, DefaultBrand = "Rolmar" },
                    new DeliveryPriceListSettings { Name = "JAG API", IntegrationCompany = IntegrationCompany.Gaska, DefaultBrand = "JAG" }
                ]
            },
            prices ?? Prices(),
            OfferSettings(),
            [new AllegroResponsibleProducer { AllegroId = "prod", Name = "Rolmar", TradeName = "Rolmar Trade sp. z o.o.", Email = "sekretariat@rolmar.pl", CountryCode = "PL", Street = "Kobiałka", PostalCode = "09-411", City = "Płock" }],
            [new AllegroResponsiblePerson { AllegroId = "person", Name = "JS AGRO", Email = "jsagro@wp.pl", CountryCode = "PL", Street = "Piłsudskiego 41", PostalCode = "17-100", City = "Bielsk Podlaski" }]);

        private static InPostSourceOffer Offer(params (string Name, string Value, string? Unit)[] specifications) => new()
        {
            Id = "123",
            DeliveryName = "Mały Asortyment Rolmar",
            Name = "Elektrozawór 3/2 G1/2\" 12V Waryński",
            CategoryId = 252216,
            Price = 358.40m,
            Images = "[\"https://a.allegroimg.com/original/1\",\"https://a.allegroimg.com/original/2\",\"https://a.allegroimg.com/original/1\"]",
            HandlingTime = "PT48H",
            ResponsibleProducer = "prod",
            ResponsiblePerson = "person",
            Descriptions =
            [
                new AllegroOfferDescription { SectionId = 1, Type = "IMAGE", Content = "https://a.allegroimg.com/original/3" },
                new AllegroOfferDescription { SectionId = 2, Type = "TEXT", Content = "<p><b>Elektrozawór</b></p>" }
            ],
            OfferParameters = [new NamedValues { Name = "Stan", Values = ["Nowy"] }],
            Product = new RolmarProduct
            {
                Code = "W-E12DVS3/2-80L",
                Name = "Elektrozawór 3/2 Waryński",
                Ean = "5902287148831",
                InStock = 24,
                Unit = "szt",
                PriceGross = 295.19m,
                Weight = 4.4f,
                Substitutes = "ABC-1, ABC-2",
                Parameters = [new ProductParameter { Name = "Producent części", Value = "nieznany producent" }],
                Specifications = specifications.Select(s => new ProductSpecification { Name = s.Name, Value = s.Value, UnitName = s.Unit! }).ToList()
            }
        };

        private static List<AttributeDefinition> PartAttributes() =>
        [
            new() { Id = "a1", Name = "Numer katalogowy części", Type = "TEXT_VALUE", ExpectedValue = "NULL_OR_ONE", Lang = "pl_PL" },
            new() { Id = "a2", Name = "Numery katalogowe zamienników", Type = "TEXT_VALUE", ExpectedValue = "ANY", Lang = "pl_PL" },
            new() { Id = "a3", Name = "Producent części", Type = "TEXT_VALUE", ExpectedValue = "NULL_OR_ONE", Lang = "pl_PL" },
            new() { Id = "a4", Name = "Jakość części (zgodnie z GVO)", Type = "TEXT_VALUE", ExpectedValue = "NULL_OR_ONE", Lang = "pl_PL" }
        ];

        [Fact]
        public void Price_is_built_from_purchase_price_not_copied_from_allegro()
        {
            var price = InPostPricing.Calculate(new RolmarProduct { PriceGross = 295.19m }, Prices());

            // 295.19 * 1.05 = 309.95 + 8.99 wysyłki = 318.94 (prowizja 0%).
            Assert.Equal(5m, price.MarginPercent);
            Assert.Equal(318.94m, price.Final);
        }

        [Fact]
        public void Commission_is_charged_on_the_whole_price_including_shipping()
        {
            var price = InPostPricing.Calculate(new RolmarProduct { PriceGross = 100m }, Prices(shipping: 10m, commission: 10m));

            // (100 * 1.05 + 10) * 1.10 = 126.50
            Assert.Equal(126.50m, price.Final);
        }

        [Theory]
        [InlineData(1, 18.45)]   // gabaryt: 15 netto * 1.23
        [InlineData(2, 300.12)]  // niestandardowy: 244 netto * 1.23
        [InlineData(0, 0)]
        public void Bulky_and_custom_delivery_surcharges_are_added_gross(int deliveryType, decimal expectedSurcharge)
        {
            var price = InPostPricing.Calculate(new RolmarProduct { PriceGross = 40m, DeliveryType = deliveryType }, Prices(shipping: 0m));

            Assert.Equal(expectedSurcharge, price.DeliveryTypeSurcharge);
            Assert.Equal(Math.Round(40m * 1.15m + expectedSurcharge, 2), price.Final);
        }

        [Fact]
        public void Accepted_price_is_used_while_a_suspicious_price_drop_is_pending()
        {
            var product = new RolmarProduct { PriceGross = 10m, AcceptedPriceGross = 100m, PriceDropDetectedAt = DateTime.UtcNow };

            Assert.Equal(100m, InPostPricing.PurchasePriceGross(product));
        }

        [Fact]
        public void Multi_value_attribute_is_capped_at_inpost_limit()
        {
            var offer = Offer();
            offer.Product.Substitutes = string.Join(", ", Enumerable.Range(1, 48).Select(i => $"ZAM-{i}")) + ", zam-1";

            var substitutes = Builder().Build(offer, TractorCategory, PartAttributes()).Proposal!
                .Product.Attributes!.Single(a => a.Id == "a2");

            Assert.Equal(InPostOfferBuilder.MaxMultiValues, substitutes.Values.Count);
            Assert.Equal(new[] { "ZAM-1", "ZAM-2", "ZAM-3", "ZAM-4", "ZAM-5" }, substitutes.Values);
        }

        [Fact]
        public void Builds_full_offer()
        {
            var result = Builder().Build(Offer(), TractorCategory, PartAttributes());

            Assert.False(result.IsSkipped, result.SkipReason);
            var p = result.Proposal!;

            Assert.Equal("W-E12DVS3/2-80L", p.ExternalId);
            Assert.Equal("W-E12DVS3/2-80L", p.Product.Sku);
            Assert.Equal("W-E12DVS3/2-80L", p.Product.ManufacturerProductNumber);
            Assert.Equal("5902287148831", p.Product.Ean);
            Assert.Equal("Waryński", p.Product.Brand);
            Assert.Equal(TractorCategory, p.Product.CategoryId);
            Assert.StartsWith("<p><b>Elektrozawór</b></p>", p.Product.Description);
            Assert.True(InPostOfferBuilder.PlainLength(p.Product.Description) >= InPostOfferBuilder.MinDescriptionLength);
            Assert.Equal(24, p.Stock.Quantity);
            Assert.Equal("UNIT", p.Stock.Unit);
            Assert.Equal("23%", p.Price.TaxRateInfo);
            Assert.Equal(2, p.ShippingTime!.DaysToShip);
            Assert.Equal(4400, p.Product.Dimension!.Weight);
            Assert.Equal("Zwrot 14 dni", p.PostSale!.ReturnPolicy!.Description);

            // Galeria bez duplikatów, zdjęcie z opisu na końcu.
            Assert.Equal(new[] { "https://a.allegroimg.com/original/1", "https://a.allegroimg.com/original/2", "https://a.allegroimg.com/original/3" },
                p.Images!.Select(i => i.FileUrl));
            Assert.Equal(new[] { 1, 2, 3 }, p.Images!.Select(i => i.Priority));

            Assert.Equal("Rolmar Trade sp. z o.o.", p.Gpsr!.Manufacturer!.Name);
            Assert.Equal("Kobiałka, 09-411 Płock", p.Gpsr.Manufacturer.UnstructuredAddress);
            Assert.Equal("JS AGRO", p.Gpsr.Manufacturer.ResponsiblePersonDetails!.Name);
        }

        [Fact]
        public void Attributes_are_filled_by_name_and_meaningless_values_are_replaced()
        {
            var p = Builder().Build(Offer(), TractorCategory, PartAttributes()).Proposal!;
            var byId = p.Product.Attributes!.ToDictionary(a => a.Id, a => a.Values);

            Assert.Equal(new[] { "W-E12DVS3/2-80L" }, byId["a1"]);
            Assert.Equal(new[] { "ABC-1", "ABC-2" }, byId["a2"]);
            // "nieznany producent" z parametru zastępuje marka.
            Assert.Equal(new[] { "Waryński" }, byId["a3"]);
            // Dostawca nie podał jakości - zamiennik porównywalny z oryginałem.
            Assert.Equal(new[] { "P - zamiennik o jakości porównywalnej do oryginału" }, byId["a4"]);
        }

        [Fact]
        public void Part_quality_from_supplier_wins_over_default()
        {
            var offer = Offer();
            offer.OfferParameters.Add(new NamedValues { Name = "Jakość części (zgodnie z GVO)", Values = ["O - oryginał"] });

            var byId = Builder().Build(offer, TractorCategory, PartAttributes()).Proposal!.Product.Attributes!.ToDictionary(a => a.Id, a => a.Values);

            Assert.Equal(new[] { "O - oryginał" }, byId["a4"]);
        }

        [Fact]
        public void Dimensions_are_sent_in_millimetres_longest_side_as_length()
        {
            var p = Builder().Build(Offer(("Długość", "40", "cm"), ("Szerokość", "12", "cm"), ("Wysokość", "8", "cm")), TractorCategory, PartAttributes()).Proposal!;

            Assert.Equal(400, p.Product.Dimension!.Length);
            Assert.Equal(120, p.Product.Dimension.Width);
            Assert.Equal(80, p.Product.Dimension.Height);
        }

        [Fact]
        public void Price_list_parcel_is_used_when_product_has_no_dimensions()
        {
            var builder = new InPostOfferBuilder(
                new Allegro.JSAGRO.InPost.ProductsService.Settings.AppSettings
                {
                    MinProductStock = 2,
                    DeliveryPriceLists =
                    [
                        new DeliveryPriceListSettings { Name = "Mały Asortyment Rolmar", DefaultBrand = "Rolmar", FallbackLengthCm = 41, FallbackWidthCm = 64, FallbackHeightCm = 38 }
                    ]
                },
                Prices(), OfferSettings(), [], []);

            var withoutDimensions = builder.Build(Offer(), TractorCategory, PartAttributes()).Proposal!.Product.Dimension!;

            Assert.Equal(640, withoutDimensions.Length);
            Assert.Equal(410, withoutDimensions.Width);
            Assert.Equal(380, withoutDimensions.Height);
            Assert.Equal(4400, withoutDimensions.Weight);

            // Znane wymiary produktu mają pierwszeństwo przed paczką z cennika.
            var withDimensions = builder.Build(Offer(("Długość", "40", "cm"), ("Szerokość", "12", "cm"), ("Wysokość", "8", "cm")), TractorCategory, PartAttributes()).Proposal!.Product.Dimension!;

            Assert.Equal(400, withDimensions.Length);

            // Jeden znany bok ponad limit - paczka z cennika go nie "ukrywa".
            Assert.Contains("Za duży", builder.Build(Offer(("Długość", "150", "cm")), TractorCategory, PartAttributes()).SkipReason);
        }

        [Fact]
        public void Product_longer_than_standard_parcel_is_skipped()
        {
            var result = Builder().Build(Offer(("Długość", "130", "cm")), TractorCategory, PartAttributes());

            Assert.True(result.IsSkipped);
            Assert.Contains("Za duży", result.SkipReason);
        }

        [Fact]
        public void Product_heavier_than_courier_limit_is_skipped()
        {
            var offer = Offer();
            offer.Product.Weight = 31.5f;

            Assert.Contains("Za ciężki", Builder().Build(offer, TractorCategory, PartAttributes()).SkipReason);
        }

        [Fact]
        public void Product_below_minimum_stock_is_skipped()
        {
            var offer = Offer();
            offer.Product.InStock = 1;

            Assert.True(Builder().Build(offer, TractorCategory, PartAttributes()).IsSkipped);
        }

        [Fact]
        public void Brand_falls_back_to_supplier_category_then_default()
        {
            var builder = Builder();
            var offer = Offer();
            offer.Name = offer.Product.Name = "Wąż hydrauliczny DN10";

            Assert.Equal("Rolmar", builder.ResolveBrand(offer));

            offer.DeliveryName = "JAG API";
            Assert.Equal("JAG", builder.ResolveBrand(offer));

            offer.SupplierCategoryPaths.Add("CZĘŚCI ORYGINALNE URSUS>C-330");
            Assert.Equal("URSUS", builder.ResolveBrand(offer));
        }

        [Theory]
        [InlineData("5902287148831", "5902287148831")]
        [InlineData(" 590-2287148831 ", "5902287148831")]
        [InlineData("123", null)]
        [InlineData(null, null)]
        public void Only_valid_ean_is_sent(string? ean, string? expected) =>
            Assert.Equal(expected, InPostOfferBuilder.NormalizeEan(ean));

        private static List<InPostCategory> InPostTree() =>
        [
            new()
            {
                Id = "moto", Name = "Motoryzacja", Children =
                [
                    new()
                    {
                        Id = "maszyny", Name = "Części do maszyn i innych pojazdów", Children =
                        [
                            new()
                            {
                                Id = "rolnicze", Name = "Części do maszyn rolniczych", Children =
                                [
                                    new() { Id = TractorCategory, Name = "Do traktorów", Leaf = true }
                                ]
                            }
                        ]
                    },
                    new()
                    {
                        Id = "chemia", Name = "Chemia samochodowa", Children =
                        [
                            new() { Id = "oleje", Name = "Oleje silnikowe", Leaf = true },
                            new() { Id = "pozostala", Name = "Pozostała chemia samochodowa", Leaf = true }
                        ]
                    }
                ]
            },
            new()
            {
                Id = "dom", Name = "Dom i ogród", Children =
                [
                    new() { Id = "narzedzia", Name = "Narzędzia", Children = [new() { Id = "klucze", Name = "Klucze", Leaf = true }] }
                ]
            }
        ];

        private static List<AllegroCategoryNode> AllegroTree() =>
        [
            new() { CategoryId = 3, Name = "Motoryzacja" },
            new() { CategoryId = 99022, Name = "Części do maszyn i innych pojazdów", ParentId = 3 },
            new() { CategoryId = 252182, Name = "Części do maszyn rolniczych", ParentId = 99022 },
            new() { CategoryId = 252204, Name = "Do traktorów", ParentId = 252182 },
            new() { CategoryId = 252216, Name = "Układ hydrauliczny", ParentId = 252204 },
            new() { CategoryId = 5, Name = "Dom i Ogród" },
            new() { CategoryId = 1000, Name = "Narzędzia", ParentId = 5 },
            new() { CategoryId = 1001, Name = "Klucze", ParentId = 1000 },
            new() { CategoryId = 1002, Name = "Klucze nasadowe", ParentId = 1001 },
            new() { CategoryId = 2000, Name = "Chemia samochodowa", ParentId = 3 },
            new() { CategoryId = 2001, Name = "Preparaty do mycia", ParentId = 2000 },
            new() { CategoryId = 4000, Name = "Firma i usługi" }
        ];

        [Fact]
        public void Category_is_mapped_through_the_nearest_mapped_ancestor()
        {
            var mapper = new CategoryMapper(AllegroTree(), new Dictionary<string, string> { ["252204"] = TractorCategory }, InPostTree());

            Assert.Equal(TractorCategory, mapper.Map(252216).InPostCategoryId);
            Assert.Equal(TractorCategory, mapper.Map(252204).InPostCategoryId);
        }

        [Fact]
        public void Category_is_matched_by_name_path_when_inpost_tree_is_shallower()
        {
            var mapper = new CategoryMapper(AllegroTree(), new Dictionary<string, string>(), InPostTree());

            // "Dom i Ogród > Narzędzia > Klucze > Klucze nasadowe" -> liść InPost "Klucze" (wielkość liter bez znaczenia).
            Assert.Equal("klucze", mapper.Map(1002).InPostCategoryId);
            // Brak zgodnej nazwy pod rodzicem -> jego liść "Pozostała...".
            Assert.Equal("pozostala", mapper.Map(2001).InPostCategoryId);
        }

        [Fact]
        public void Branch_aliases_and_path_values_in_the_map_are_supported()
        {
            var tree = AllegroTree();
            tree.Add(new() { CategoryId = 2100, Name = "Chemia", ParentId = 3 });
            tree.Add(new() { CategoryId = 2101, Name = "Oleje silnikowe", ParentId = 2100 });

            var mapper = new CategoryMapper(
                tree,
                new Dictionary<string, string> { ["4000"] = "Dom i ogród > Narzędzia > Klucze" },
                InPostTree(),
                [new CategoryPathAlias { From = "Motoryzacja > Chemia", To = "Motoryzacja > Chemia samochodowa" }]);

            // Allegro "Motoryzacja > Chemia > Oleje silnikowe" → InPost "Motoryzacja > Chemia samochodowa > Oleje silnikowe".
            Assert.Equal("oleje", mapper.Map(2101).InPostCategoryId);
            // Wartość mapy podana jako ścieżka zamienia się na UUID kategorii.
            Assert.Equal("klucze", mapper.Map(4000).InPostCategoryId);
        }

        [Fact]
        public void Unknown_or_unmatched_category_has_a_reason()
        {
            var mapper = new CategoryMapper(AllegroTree(), new Dictionary<string, string>(), InPostTree());

            Assert.Null(mapper.Map(321505).InPostCategoryId);
            Assert.Contains("Brak nazwy kategorii", mapper.Map(321505).Reason);
            Assert.Contains("Brak odpowiednika", mapper.Map(4000).Reason);
            // Rodzic bez liścia "Pozostałe" nie może przyjąć oferty.
            Assert.Null(mapper.Map(252182).InPostCategoryId);
        }

        [Fact]
        public void Short_description_is_completed_with_product_data()
        {
            var offer = Offer(("Średnica", "12", "mm"));
            offer.Product.Fits = "Ursus C-360";

            var description = InPostOfferBuilder.BuildDescription(offer, "Waryński");

            Assert.StartsWith("<p><b>Elektrozawór</b></p>", description);
            Assert.Contains("Parametry/Wymiary:", description);
            Assert.Contains("Ursus C-360", description);
            Assert.True(InPostOfferBuilder.PlainLength(description) >= InPostOfferBuilder.MinDescriptionLength);
        }

        [Fact]
        public void Description_without_any_product_data_gets_generic_paragraph()
        {
            var offer = Offer();
            offer.Descriptions.Clear();
            offer.Product.Description = null;

            var description = InPostOfferBuilder.BuildDescription(offer, "Waryński");

            Assert.Contains("marka Waryński, kod produktu W-E12DVS3/2-80L", description);
            Assert.True(InPostOfferBuilder.PlainLength(description) >= InPostOfferBuilder.MinDescriptionLength);
        }

        [Theory]
        [InlineData("Motoryzacja > Części do maszyn rolniczych > Do traktorów", true)]
        [InlineData("Dom i ogród > Narzędzia > Szczypce, nożyce, obcęgi", false)]
        public void Category_rejection_applies_only_to_the_rejected_category(string path, bool rejected)
        {
            const string errors = "PRODUCT_DESCRIPTION_NOT_VALID: Opis za krótki; CATEGORY_INCORRECT: Kategoria oferty 'Motoryzacja > Części do maszyn rolniczych > Do traktorów' jest nieprawidłowa.";

            Assert.Equal(rejected, Allegro.JSAGRO.InPost.ProductsService.Services.InPostService.IsCategoryRejected(errors, path));
            Assert.False(Allegro.JSAGRO.InPost.ProductsService.Services.InPostService.IsCategoryRejected(null, path));
        }

        [Fact]
        public void Rejected_image_is_dropped_and_other_names_stay_the_same()
        {
            var offer = Offer();
            offer.Images = "[\"https://a.allegroimg.com/original/1\",\"https://a.allegroimg.com/original/2\",\"https://a.allegroimg.com/original/3\"]";
            offer.RejectedImageUrls = new HashSet<string> { "https://a.allegroimg.com/original/2" };

            var images = Builder().BuildImages(offer);

            Assert.Equal(new[] { "https://a.allegroimg.com/original/1", "https://a.allegroimg.com/original/3" }, images.Select(i => i.FileUrl));
            Assert.EndsWith("-3.jpg", images[1].FileName);
            Assert.Equal(new[] { 1, 2 }, images.Select(i => i.Priority));
        }

        [Fact]
        public void Image_names_are_read_from_image_error_only()
        {
            const string error = "IMAGE_NOT_FOUND: Wszystkie zdjęcia produktu muszą być prawidłowe. Nieprawidłowe zdjęcia: w9132-680k-6.jpg (niezgodne z wymaganiami - Wymiary zdjęcia nie spełniają minimalnych wymagań (minimalna wysokość 50 px, minimalna szerokość 50 px, minimalny rozmiar pliku 1 kB)), w9132-680k-7.jpg (brak pliku)";

            Assert.Equal(new[] { "w9132-680k-6.jpg", "w9132-680k-7.jpg" }, InPostService.RejectedImageNames(error).OrderBy(n => n));
            Assert.Empty(InPostService.RejectedImageNames("PRODUCT_DESCRIPTION_NOT_VALID: plik a-1.jpg"));
            Assert.Empty(InPostService.RejectedImageNames(null));
        }

        [Fact]
        public void Product_without_weight_gets_fallback_weight()
        {
            var offer = Offer();
            offer.Product.Weight = 0;
            offer.Weight = 0;

            var result = Builder().Build(offer, TractorCategory, PartAttributes());

            Assert.Equal(1000, result.Proposal!.Product.Dimension!.Weight);
            Assert.Contains(result.Warnings, w => w.StartsWith("Brak wagi produktu"));
        }

        [Fact]
        public void Hinted_category_skips_every_category_rejected_before()
        {
            // WMK006: InPost odrzucił "Pozostałe narzędzia", potem "Pasy narzędziowe" - bez pamięci
            // odrzuconych serwis wracał do pierwszej i krążył między nimi.
            var rejected = InPostService.ParseRejectedCategories("pozostale;pasy");
            var hints = new[] { "pozostale", "pozostale", "pasy", "pasy", "pasy", "mlotki", null };

            Assert.Equal("mlotki", InPostService.PickHintedCategory(hints, rejected, _ => true));
            Assert.Null(InPostService.PickHintedCategory(new[] { "pozostale", "pasy" }, rejected, _ => true));
            Assert.Null(InPostService.PickHintedCategory(new[] { "galaz" }, rejected, id => id != "galaz"));
        }

        [Fact]
        public void Required_attribute_without_source_value_is_reported_missing()
        {
            var definitions = PartAttributes();
            definitions.Add(new() { Id = "e1", Name = "Klasa efektywności energetycznej", Type = "TEXT_VALUE", ExpectedValue = "ONE", Lang = "pl_PL" });
            definitions.Add(new() { Id = "e2", Name = "Klasa efektywności energetycznej - stara klasyfikacja", Type = "TEXT_VALUE", ExpectedValue = "NULL_OR_ONE", Lang = "pl_PL" });
            definitions.Add(new() { Id = "e3", Name = "Marka", Type = "TEXT_VALUE", ExpectedValue = "ONE", Lang = "pl_PL" });

            var missing = Builder().MissingRequiredAttributes(Offer(), definitions);

            Assert.Equal(new[] { "Klasa efektywności energetycznej" }, missing);
        }

        [Fact]
        public void Category_is_rejected_only_for_missing_required_attribute_named_in_error()
        {
            const string errors = "CATEGORY_ATTRIBUTES_INCORRECT: Atrybut 'Klasa efektywności energetycznej' wymaga dokładnie jednej wartości o typie tekst.";
            var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Klasa efektywności energetycznej" };

            Assert.True(InPostService.IsMissingAttributeRejected(errors, missing));
            Assert.False(InPostService.IsMissingAttributeRejected(errors, new HashSet<string>()));
            Assert.False(InPostService.IsMissingAttributeRejected("CATEGORY_INCORRECT: Kategoria 'X' jest nieprawidłowa.", missing));
        }

        [Fact]
        public void Hints_are_queried_by_ean_first_then_by_shortened_name()
        {
            Assert.Equal(
                new[] { "ean=5902287223293", "name=Grabie%20do%20li%C5%9Bci", "name=Grabie%20do", "name=Grabie" },
                InPostService.HintQueries(" 5902287223293 ", "Grabie do liści"));

            // Bez EAN (albo z czymś, co EAN-em nie jest) - tylko nazwa.
            Assert.Equal(new[] { "name=Szczypce" }, InPostService.HintQueries(null, "Szczypce"));
            Assert.Equal(new[] { "name=Szczypce" }, InPostService.HintQueries("brak", "Szczypce"));
        }

        [Fact]
        public void Rejected_categories_round_trip()
        {
            var set = InPostService.ParseRejectedCategories(null);
            set.Add("a"); set.Add("b"); set.Add("a");

            Assert.Equal("a;b", InPostService.JoinRejectedCategories(set));
            Assert.Equal(2, InPostService.ParseRejectedCategories(" a ; b ;").Count);
        }

        [Theory]
        [InlineData("Żarówka 12V 2W BA9s TEGER, (sprzedawane po 10)", "Żarówka 12V 2W BA9s TEGER, (sprzedawane po 10)")]
        [InlineData("Opaska zaciskowa 10 szt", "Opaska zaciskowa 10 szt")]
        [InlineData("Śruba M12x10 kl. 8.8", "Śruba M12x10 kl. 8.8 (opak. 10 szt.)")]
        public void Package_size_is_added_to_name_only_when_missing(string name, string expected)
        {
            Assert.Equal(expected, InPostOfferBuilder.WithPackageSize(name, 10));
        }

        [Fact]
        public void Package_suffix_always_fits_in_name()
        {
            var name = InPostOfferBuilder.WithPackageSize(new string('a', 200), 25);

            Assert.Equal(150, name.Length);
            Assert.EndsWith(" (opak. 25 szt.)", name);
        }

        [Theory]
        [InlineData("opak", 10, 10)]
        [InlineData("opak", 1, 1)]
        [InlineData("szt.", 10, 1)]
        public void Package_size_counts_only_for_package_unit(string unit, decimal package, int expected)
        {
            Assert.Equal(expected, InPostOfferBuilder.PackageSize(new RolmarProduct { Unit = unit, Package = package }));
        }

        [Fact]
        public void Packaged_product_is_sold_as_set_with_note_in_description()
        {
            var offer = Offer();
            offer.Product.Unit = "opak";
            offer.Product.Package = 10;

            var p = Builder().Build(offer, TractorCategory, PartAttributes()).Proposal!;

            Assert.Equal("SET", p.Stock.Unit);
            Assert.StartsWith("<p><b>Sprzedawane w opakowaniu po 10 szt.", p.Product.Description);
            Assert.EndsWith("(opak. 10 szt.)", p.Product.Name);
        }

        [Fact]
        public void Long_description_is_left_as_is()
        {
            var offer = Offer(("Średnica", "12", "mm"));
            var text = "<p>" + string.Concat(Enumerable.Repeat("Solidny elektrozawór do instalacji hydraulicznej. ", 5)).Trim() + "</p>";
            offer.Descriptions = [new AllegroOfferDescription { SectionId = 1, Type = "TEXT", Content = text }];

            var description = InPostOfferBuilder.BuildDescription(offer, "Waryński");

            Assert.DoesNotContain("Parametry/Wymiary:", description);
            Assert.DoesNotContain("fabrycznie nowy", description);
        }
    }
}
