using JSAGROSyncServices.Contracts.Data.Enums;
using JSAGROSyncServices.Products.Configuration;
using Dapper;
using JSAGROSyncServices.Contracts.Interfaces;
using JSAGROSyncServices.Contracts.Models;
using JSAGROSyncServices.Infrastructure.Data;
using System.Data;
using JSAGROSyncServices.Infrastructure.Helpers;
using JSAGROSyncServices.Products.Helpers;
using JSAGROSyncServices.Products.Settings;
using Microsoft.Extensions.Options;
using System.Text.RegularExpressions;

namespace JSAGROSyncServices.Products.Repositories
{
    public class ProductRepository : IProductRepository
    {
        /// <summary>Ile kodow wysylac w jednym parametrze tabelarycznym przy odnotowywaniu obecnosci.</summary>
        private const int SeenBatchSize = 10000;

        private readonly DapperContext _context;
        private readonly ServiceContext _service;
        private readonly ILogger<ProductRepository> _logger;
        private readonly AppSettings _appSettings;
        private readonly PriceSettings _priceSettings;
        private readonly SyncPipeline _pipeline;

        public ProductRepository(DapperContext context, ILogger<ProductRepository> logger, IOptions<AppSettings> appSettings, IOptions<PriceSettings> priceSettings, ServiceContext serviceContext, SyncPipeline pipeline)
        {
            _context = context;
            _service = serviceContext;
            _logger = logger;
            _appSettings = appSettings.Value;
            _priceSettings = priceSettings.Value;
            _pipeline = pipeline;
        }

        public async Task UpsertProductsBatchAsync(List<RolmarProduct> products, CancellationToken ct)
        {
            if (products == null || products.Count == 0)
                return;

            using var connection = _context.CreateConnection();
            connection.Open();

            if (_service.Company == IntegrationCompany.Gaska)
                await PrepareGaskaProductsAsync(connection, products);

            var table = new DataTable();
            table.Columns.Add("Code", typeof(string));
            table.Columns.Add("Name", typeof(string));
            table.Columns.Add("SupplierLogo", typeof(string));
            table.Columns.Add("SupplierName", typeof(string));
            table.Columns.Add("Description", typeof(string));
            table.Columns.Add("CustomerCode", typeof(string));
            table.Columns.Add("Ean", typeof(string));
            table.Columns.Add("InStock", typeof(double));
            table.Columns.Add("Weight", typeof(double));
            table.Columns.Add("Fits", typeof(string));
            table.Columns.Add("Unit", typeof(string));
            table.Columns.Add("CurrencyPrice", typeof(string));
            table.Columns.Add("Substitutes", typeof(string));
            table.Columns.Add("IntegrationCompany", typeof(int));
            table.Columns.Add("IntegrationId", typeof(int));
            table.Columns.Add("DeliveryType", typeof(int));
            table.Columns.Add("PriceNet", typeof(decimal));
            table.Columns.Add("PriceGross", typeof(decimal));
            table.Columns.Add("Package", typeof(decimal));
            table.Columns.Add("BlockedReturn", typeof(bool));
            table.Columns.Add("ShippingClass", typeof(string));

            foreach (var product in products)
            {
                table.Rows.Add(
                    product.Code,
                    product.Name ?? string.Empty,
                    product.SupplierLogo ?? (object)DBNull.Value,
                    product.SupplierName ?? (object)DBNull.Value,
                    product.Description ?? (object)DBNull.Value,
                    product.CustomerCode ?? (object)DBNull.Value,
                    product.Ean ?? (object)DBNull.Value,
                    // Brak stanu w danych = zostaw stan z bazy (procedura traktuje NULL jako "bez zmian").
                    product.HasStock ? Convert.ToDouble(product.InStock) : DBNull.Value,
                    Convert.ToDouble(product.Weight),
                    product.Fits ?? (object)DBNull.Value,
                    product.Unit ?? (object)DBNull.Value,
                    product.CurrencyPrice ?? (object)DBNull.Value,
                    product.Substitutes ?? (object)DBNull.Value,
                    (int)_service.Company,
                    product.IntegrationId,
                    product.DeliveryType,
                    product.PriceNet,
                    product.PriceGross,
                    product.Package,
                    product.BlockedReturn,
                    product.ShippingClass ?? (object)DBNull.Value);
            }

            await connection.ExecuteAsync(
                new CommandDefinition(
                    "RolmarProducts_UpsertBatch",
                    new
                    {
                        Products = table.AsTableValuedParameter("dbo.RolmarProductUpsertType"),
                        // Zapis ceny zakupu decyduje o blokadzie - dlatego limit idzie razem z danymi.
                        MaxPriceDropPercent = _priceSettings.MaxPriceDropPercent
                    },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));

            await ReplaceSpecificationsBatchAsync(connection, products, ct);
        }

        /// <summary>
        /// Gaska przysyla nazwy wymagajace oczyszczenia (kody JAG, marki, numery zamienne), a jej
        /// lista produktow nie niesie czesci danych, ktore znaja dopiero szczegoly. Jedno i drugie
        /// wymaga stanu z bazy, wiec dociagamy go jednym zapytaniem na paczke.
        /// </summary>
        private async Task PrepareGaskaProductsAsync(IDbConnection connection, List<RolmarProduct> products)
        {
            var codes = products
                .Select(p => p.Code)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (codes.Count == 0)
                return;

            var existingRows = (await connection.QueryAsync<(string Code, string? Substitutes, string? Fits, decimal Package, string? RootBrand)>(
                @"SELECT rp.Code, rp.Substitutes, rp.Fits, rp.Package, pa.Name AS RootBrand
                  FROM RolmarProducts rp
                  LEFT JOIN ProductApplications pa ON pa.ProductId = rp.Id AND pa.ParentID = 0
                  WHERE rp.IntegrationCompany = @IntegrationCompany
                    AND rp.Code IN @Codes",
                new { IntegrationCompany = _service.Company, Codes = codes })).ToList();

            var savedByCode = existingRows
                .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var rootBrandsByCode = existingRows
                .Where(x => !string.IsNullOrWhiteSpace(x.RootBrand))
                .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(x => x.RootBrand!).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    StringComparer.OrdinalIgnoreCase);

            foreach (var product in products)
            {
                rootBrandsByCode.TryGetValue(product.Code, out var rootBrands);

                // Lista produktow nie niesie zamiennikow ani wielokrotnosci opakowania - bez
                // przepisania zapisanych wartosci MERGE wyczyscilby je co cykl.
                if (savedByCode.TryGetValue(product.Code, out var saved))
                    SupplierProductMerge.CarryOverDetailOnlyFields(product, saved.Substitutes, saved.Package, saved.Fits);

                product.Name = FixName(
                    product.Name,
                    product.Code,
                    product.SupplierName,
                    rootBrands,
                    product.Substitutes?.Split(',').Distinct().ToList());
            }
        }

        private async Task ReplaceSpecificationsBatchAsync(IDbConnection connection, List<RolmarProduct> products, CancellationToken ct)
        {
            var withSpecs = products.Where(p => p.Specifications != null).ToList();

            if (withSpecs.Count == 0)
                return;

            var codes = new DataTable();
            codes.Columns.Add("Code", typeof(string));

            var items = new DataTable();
            items.Columns.Add("Code", typeof(string));
            items.Columns.Add("Name", typeof(string));
            items.Columns.Add("Value", typeof(string));
            items.Columns.Add("UnitName", typeof(string));

            foreach (var product in withSpecs)
            {
                if (string.IsNullOrWhiteSpace(product.Code))
                    continue;

                codes.Rows.Add(product.Code);

                foreach (var spec in product.Specifications!)
                {
                    if (string.IsNullOrWhiteSpace(spec.Name))
                        continue;

                    items.Rows.Add(product.Code, spec.Name, spec.Value ?? (object)DBNull.Value, spec.UnitName ?? (object)DBNull.Value);
                }
            }

            if (codes.Rows.Count == 0)
                return;

            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ProductSpecifications_ReplaceBatch",
                    new
                    {
                        IntegrationCompany = _service.Company,
                        Codes = codes.AsTableValuedParameter("dbo.ProductCodeType"),
                        Items = items.AsTableValuedParameter("dbo.ProductSpecificationBatchType")
                    },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));
        }

        public async Task<List<int>> GetProductsForDetailUpdate(int limit, CancellationToken ct)
        {
            using var conn = _context.CreateConnection();
            return (await conn.QueryAsync<int>(
                "RolmarProducts_GetForDetailUpdate",
                new { Limit = limit, IntegrationCompany = _service.Company },
                commandType: CommandType.StoredProcedure,
                commandTimeout: 900)).ToList();
        }

        public async Task<List<string>> GetProductCodesForDetailUpdate(int limit, int refreshAfterDays, CancellationToken ct)
        {
            using var conn = _context.CreateConnection();
            return (await conn.QueryAsync<string>(
                new CommandDefinition(
                    "RolmarProducts_GetCodesForDetailUpdate",
                    new { Limit = limit, IntegrationCompany = _service.Company, RefreshAfterDays = refreshAfterDays },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct))).ToList();
        }

        public async Task MarkDetailsFetched(IEnumerable<string> codes, CancellationToken ct)
        {
            var table = new DataTable();
            table.Columns.Add("Code", typeof(string));

            foreach (var code in codes.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase))
                table.Rows.Add(code);

            if (table.Rows.Count == 0)
                return;

            using var conn = _context.CreateConnection();

            await conn.ExecuteAsync(
                new CommandDefinition(
                    "RolmarProducts_MarkDetailsFetched",
                    new
                    {
                        IntegrationCompany = _service.Company,
                        Codes = table.AsTableValuedParameter("dbo.ProductCodeType")
                    },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));
        }

        public async Task MarkProductsSeenAsync(IEnumerable<string> codes, CancellationToken ct)
        {
            var distinct = codes
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinct.Count == 0)
                return;

            using var conn = _context.CreateConnection();
            conn.Open();

            // Katalog dostawcy to nawet kilkaset tysiecy kodow - jeden parametr tabelaryczny
            // tej wielkosci potrafi przeciazyc plan zapytania, wiec idziemy porcjami.
            foreach (var batch in distinct.Chunk(SeenBatchSize))
            {
                var table = new DataTable();
                table.Columns.Add("Code", typeof(string));

                foreach (var code in batch)
                    table.Rows.Add(code);

                await conn.ExecuteAsync(
                    new CommandDefinition(
                        "RolmarProducts_MarkSeen",
                        new
                        {
                            IntegrationCompany = _service.Company,
                            Codes = table.AsTableValuedParameter("dbo.ProductCodeType")
                        },
                        commandType: CommandType.StoredProcedure,
                        commandTimeout: 900,
                        cancellationToken: ct));
            }
        }

        public async Task<int> ArchiveMissingProductsAsync(int graceDays, IReadOnlyCollection<string> categories, CancellationToken ct)
        {
            using var conn = _context.CreateConnection();

            var result = await conn.QuerySingleAsync<ArchiveMissingResult>(
                new CommandDefinition(
                    "RolmarProducts_ArchiveMissing",
                    new
                    {
                        IntegrationCompany = _service.Company,
                        GraceDays = graceDays,
                        Categories = CategoryFilter.ToJson(categories)
                    },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));

            // Bez tego "zarchiwizowano 0" nie odrozniało braku kandydatow od wyciecia ich filtrem kategorii.
            if (result.SkippedOutsideCategories > 0)
                _logger.LogInformation(
                    "{Count} products have not been returned by the supplier beyond the grace period but sit outside the configured categories - left alone.",
                    result.SkippedOutsideCategories);

            return result.Archived;
        }

        /// <summary>Wynik archiwizacji: ile produktow oznaczono i ile pominiely kategorie.</summary>
        private sealed class ArchiveMissingResult
        {
            public int Archived { get; set; }
            public int SkippedOutsideCategories { get; set; }
        }

        /// <summary>
        /// Zapisane już dane produktów po kodzie. Dostawcy, ktorzy dziela produkt na kilka wywolan,
        /// przepisuja stad pola nieobecne w biezacej odpowiedzi - inaczej zapis wyczyscilby je w bazie.
        /// </summary>
        public async Task<Dictionary<string, RolmarProduct>> GetProductsByCodesAsync(IEnumerable<string> codes, CancellationToken ct)
        {
            var list = codes.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            if (list.Count == 0)
                return new Dictionary<string, RolmarProduct>(StringComparer.OrdinalIgnoreCase);

            using var conn = _context.CreateConnection();

            var products = await conn.QueryAsync<RolmarProduct>(
                new CommandDefinition(
                    @"SELECT Id, Code, CustomerCode, Name, Ean, Weight, Substitutes, Unit, Package, AllegroId, AllegroName, BlockedReturn, DetailsFetchedAt
                      FROM dbo.RolmarProducts
                      WHERE IntegrationCompany = @IntegrationCompany AND Code IN @Codes",
                    new { IntegrationCompany = _service.Company, Codes = list },
                    commandTimeout: 900,
                    cancellationToken: ct));

            return products
                .GroupBy(p => p.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }

        public async Task<RolmarProduct?> GetProductByIntegrationIdAsync(int integrationId, CancellationToken ct)
        {
            using var conn = _context.CreateConnection();
            return (await conn.QuerySingleOrDefaultAsync<RolmarProduct?>(
                "RolmarProducts_GetByIntegrationId",
                new { IntegrationId = integrationId, IntegrationCompany = _service.Company },
                commandType: CommandType.StoredProcedure,
                commandTimeout: 900));
        }

        public async Task<bool> UpsertProductAsync(RolmarProduct product, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();
            connection.Open();
            using var transaction = connection.BeginTransaction();

            try
            {
                var rootBrands = product.Applications?
                    .Where(a => a.ParentID == 0)
                    .Select(a => a.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToList() ??

                (await connection.QueryAsync<string>(
                    "SELECT pa.Name FROM ProductApplications pa JOIN RolmarProducts rp on rp.Id = pa.ProductId WHERE rp.Code = @ProductCode AND pa.ParentID = 0 AND IntegrationCompany = @IntegrationCompany",
                    new { ProductCode = product.Code, IntegrationCompany = _service.Company },
                    transaction))
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToList();

                var substitues = product.Substitutes ?? await connection.ExecuteScalarAsync<string>(
                  "SELECT Substitutes FROM RolmarProducts WHERE Code = @ProductCode AND NULLIF(Substitutes,'') is not null AND IntegrationCompany = @IntegrationCompany",
                  new { ProductCode = product.Code, IntegrationCompany = _service.Company },
                  transaction);

                product.Name = FixName(
                    product.Name,
                    product.Code,
                    product.SupplierName,
                    rootBrands,
                    substitues?.Split(',').ToList()
                );

                var productId = await connection.ExecuteScalarAsync<int>(
                    "RolmarProducts_Upsert",
                    new
                    {
                        Code = product.Code,
                        Name = product.Name,
                        SupplierLogo = product.SupplierLogo,
                        SupplierName = product.SupplierName,
                        Description = product.Description,
                        CustomerCode = product.CustomerCode,
                        Ean = product.Ean,
                        InStock = product.InStock,
                        Weight = product.Weight,
                        Fits = product.Fits,
                        Unit = product.Unit,
                        Currency = product.CurrencyPrice,
                        Substitutes = product.Substitutes,
                        IntegrationCompany = _service.Company,
                        IntegrationId = product.IntegrationId,
                        DeliveryType = product.DeliveryType,
                        PriceNet = product.PriceNet,
                        PriceGross = product.PriceGross,
                        Package = product.Package,
                        MaxPriceDropPercent = _priceSettings.MaxPriceDropPercent
                    },
                    transaction,
                    commandType: CommandType.StoredProcedure
                );

                if (product.Specifications?.Any() == true)
                {
                    await ReplaceSpecificationsAsync(connection, transaction, productId, product.Specifications, ct);
                }

                if (product.Packages?.Any() == true)
                {
                    await ReplacePackagesAsync(connection, transaction, productId, product.Packages, ct);
                }

                if (product.Applications?.Any() == true)
                {
                    await ReplaceApplicationsAsync(connection, transaction, productId, product.Applications, ct);
                }

                transaction.Commit();
                return true;
            }
            catch
            {
                // Rollback na zerwanym połączeniu sam rzuca i przykryłby pierwotny błąd.
                // Niedokończona transakcja i tak wycofuje się przy dispose.
                try
                {
                    transaction.Rollback();
                }
                catch (Exception rollbackEx)
                {
                    _logger.LogWarning(rollbackEx, "Rolling back the product upsert transaction failed.");
                }

                throw;
            }
        }

        private async Task ReplaceSpecificationsAsync(IDbConnection connection, IDbTransaction transaction, int productId, List<ProductSpecification> specifications, CancellationToken ct)
        {
            var table = new DataTable();
            table.Columns.Add("Name", typeof(string));
            table.Columns.Add("Value", typeof(string));
            table.Columns.Add("UnitName", typeof(string));

            foreach (var s in specifications)
            {
                table.Rows.Add(s.Name ?? string.Empty, s.Value ?? (object)DBNull.Value, s.UnitName ?? (object)DBNull.Value);
            }

            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ProductSpecifications_ReplaceByProductId",
                    new
                    {
                        ProductId = productId,
                        Items = table.AsTableValuedParameter("dbo.ProductSpecificationType")
                    },
                    transaction,
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));
        }

        private async Task ReplacePackagesAsync(IDbConnection connection, IDbTransaction transaction, int productId, List<ProductPackage> packages, CancellationToken ct)
        {
            var table = new DataTable();
            table.Columns.Add("PackUnit", typeof(string));
            table.Columns.Add("PackQty", typeof(double));
            table.Columns.Add("PackNettWeight", typeof(double));
            table.Columns.Add("PackGrossWeight", typeof(double));
            table.Columns.Add("PackEan", typeof(string));
            table.Columns.Add("PackRequired", typeof(int));

            foreach (var p in packages)
            {
                table.Rows.Add(
                    p.PackUnit ?? (object)DBNull.Value,
                    Convert.ToDouble(p.PackQty),
                    Convert.ToDouble(p.PackNettWeight),
                    Convert.ToDouble(p.PackGrossWeight),
                    p.PackEan ?? (object)DBNull.Value,
                    p.PackRequired);
            }

            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ProductPackages_ReplaceByProductId",
                    new
                    {
                        ProductId = productId,
                        Items = table.AsTableValuedParameter("dbo.ProductPackageType")
                    },
                    transaction,
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));
        }

        private async Task ReplaceApplicationsAsync(IDbConnection connection, IDbTransaction transaction, int productId, List<ProductApplication> applications, CancellationToken ct)
        {
            var table = new DataTable();
            table.Columns.Add("ApplicationId", typeof(int));
            table.Columns.Add("ParentID", typeof(int));
            table.Columns.Add("Name", typeof(string));

            foreach (var a in applications)
            {
                table.Rows.Add(a.ApplicationId, a.ParentID, a.Name ?? (object)DBNull.Value);
            }

            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ProductApplications_ReplaceByProductId",
                    new
                    {
                        ProductId = productId,
                        Items = table.AsTableValuedParameter("dbo.ProductApplicationType")
                    },
                    transaction,
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));
        }

        public async Task<List<RolmarProduct>> GetProductsWithoutDefaultCategory(CancellationToken ct)
        {
            using var connection = _context.CreateConnection();
            connection.Open();
            var productDict = new Dictionary<int, RolmarProduct>();

            await connection.QueryAsync<
                RolmarProduct,
                ProductSpecification,
                RolmarProduct>(
                "RolmarProducts_GetWithoutDefaultCategory",
                (product, spec) =>
                {
                    if (!productDict.TryGetValue(product.Id, out var existing))
                    {
                        existing = product;
                        existing.Specifications = new List<ProductSpecification>();
                        existing.Parameters = new List<ProductParameter>(); // puste

                        productDict.Add(existing.Id, existing);
                    }

                    if (spec?.Id > 0 && !existing.Specifications!.Any(s => s.Id == spec.Id))
                        existing.Specifications!.Add(spec);

                    return existing;
                },
                new { IntegrationCompany = _service.Company },
                splitOn: "Id",
                commandTimeout: 900,
                commandType: CommandType.StoredProcedure
            );

            return productDict.Values.ToList();
        }

        public async Task<List<RolmarProduct>> GetProductsToUpdateParameters(CancellationToken ct)
        {
            using var connection = _context.CreateConnection();
            connection.Open();
            var productDict = new Dictionary<int, RolmarProduct>();

            await connection.QueryAsync<
                RolmarProduct,
                ProductApplication,
                ProductSpecification,
                RolmarProduct>(
                "RolmarProducts_GetToUpdateParameters",
                (product, application, spec) =>
                {
                    if (!productDict.TryGetValue(product.Id, out var existing))
                    {
                        existing = product;
                        existing.Applications = new List<ProductApplication>();
                        existing.Specifications = new List<ProductSpecification>();
                        existing.Parameters = new List<ProductParameter>();

                        productDict.Add(existing.Id, existing);
                    }

                    if (application?.Id > 0 && !existing.Applications.Any(a => a.Id == application.Id))
                        existing.Applications.Add(application);

                    if (spec?.Id > 0 && !existing.Specifications!.Any(s => s.Id == spec.Id))
                        existing.Specifications!.Add(spec);

                    return existing;
                },
                new { IntegrationCompany = _service.Company },
                splitOn: "Id,Id",
                commandTimeout: 900,
                commandType: CommandType.StoredProcedure
            );

            return productDict.Values.ToList();
        }

        public async Task<Dictionary<int, List<int>>> GetParameterTargetCategories(CancellationToken ct)
        {
            using var connection = _context.CreateConnection();

            var rows = await connection.QueryAsync<(int ProductId, int CategoryId)>(
                new CommandDefinition(
                    "RolmarProducts_GetParameterTargetCategories",
                    new { IntegrationCompany = _service.Company },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));

            return rows
                .GroupBy(r => r.ProductId)
                .ToDictionary(g => g.Key, g => g.Select(r => r.CategoryId).Distinct().ToList());
        }

        public async Task SetParametersChecked(IEnumerable<int> productIds, CancellationToken ct)
        {
            var ids = productIds.Distinct().ToList();

            if (ids.Count == 0)
                return;

            using var connection = _context.CreateConnection();

            foreach (var chunk in ids.Chunk(5000))
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "RolmarProducts_SetParametersChecked",
                        new { ProductIds = System.Text.Json.JsonSerializer.Serialize(chunk) },
                        commandType: CommandType.StoredProcedure,
                        commandTimeout: 900,
                        cancellationToken: ct));
            }
        }

        public async Task<bool> RequestCatalogParameters(int productId, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();

            return await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition(
                    "RolmarProducts_RequestCatalogParameters",
                    new { ProductId = productId },
                    commandType: CommandType.StoredProcedure,
                    cancellationToken: ct));
        }

        public async Task RejectAllegroProduct(int productId, string? offerId, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();

            await connection.ExecuteAsync(
                new CommandDefinition(
                    "RolmarProducts_RejectAllegroProduct",
                    new { ProductId = productId, OfferId = offerId },
                    commandType: CommandType.StoredProcedure,
                    cancellationToken: ct));
        }

        public async Task<List<RolmarProduct>> GetLinksToVerify(int recheckAfterDays, int top, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();

            var products = await connection.QueryAsync<RolmarProduct>(
                new CommandDefinition(
                    "RolmarProducts_GetLinksToVerify",
                    new { IntegrationCompany = _service.Company, RecheckAfterDays = recheckAfterDays, Top = top },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));

            return products.ToList();
        }

        public async Task<Dictionary<int, List<ProductSpecification>>> GetSpecifications(IReadOnlyCollection<int> productIds, CancellationToken ct)
        {
            var result = new Dictionary<int, List<ProductSpecification>>();
            var ids = productIds.Distinct().ToList();

            if (ids.Count == 0)
                return result;

            using var connection = _context.CreateConnection();

            foreach (var chunk in ids.Chunk(5000))
            {
                var rows = await connection.QueryAsync<ProductSpecification>(
                    new CommandDefinition(
                        "ProductSpecifications_GetByProductIds",
                        new { ProductIds = System.Text.Json.JsonSerializer.Serialize(chunk) },
                        commandType: CommandType.StoredProcedure,
                        commandTimeout: 900,
                        cancellationToken: ct));

                foreach (var row in rows)
                {
                    if (!result.TryGetValue(row.ProductId, out var list))
                        result[row.ProductId] = list = new List<ProductSpecification>();

                    list.Add(row);
                }
            }

            return result;
        }

        public async Task MarkLinksVerified(IEnumerable<int> productIds, CancellationToken ct)
        {
            var ids = productIds.Distinct().ToList();

            if (ids.Count == 0)
                return;

            using var connection = _context.CreateConnection();

            foreach (var chunk in ids.Chunk(5000))
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "RolmarProducts_MarkLinksVerified",
                        new { ProductIds = System.Text.Json.JsonSerializer.Serialize(chunk) },
                        commandType: CommandType.StoredProcedure,
                        commandTimeout: 900,
                        cancellationToken: ct));
            }
        }

        public async Task<IReadOnlyList<RolmarProduct>> GetProductNumbers(CancellationToken ct)
        {
            using var connection = _context.CreateConnection();

            var rows = await connection.QueryAsync<RolmarProduct>(
                new CommandDefinition(
                    "SELECT Id, Code, CustomerCode, Substitutes FROM dbo.RolmarProducts WHERE IntegrationCompany = @IntegrationCompany",
                    new { IntegrationCompany = (int)_service.Company },
                    commandTimeout: 300,
                    cancellationToken: ct));

            return rows.ToList();
        }

        public async Task<bool> IsAllegroIdTakenByOther(string allegroId, int productId, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();

            return await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition(
                    "RolmarProducts_IsAllegroIdTaken",
                    new { AllegroId = allegroId, ProductId = productId },
                    commandType: CommandType.StoredProcedure,
                    cancellationToken: ct));
        }

        public async Task UnlinkAllegroProduct(int productId, string? offerId, bool reject, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();

            await connection.ExecuteAsync(
                new CommandDefinition(
                    "RolmarProducts_UnlinkAllegroProduct",
                    new { ProductId = productId, OfferId = offerId, Reject = reject },
                    commandType: CommandType.StoredProcedure,
                    cancellationToken: ct));
        }

        public async Task<HashSet<string>> GetRejectedAllegroIds(int productId, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();

            var ids = await connection.QueryAsync<string>(
                new CommandDefinition(
                    "RolmarProducts_GetRejectedAllegroIds",
                    new { ProductId = productId },
                    commandType: CommandType.StoredProcedure,
                    cancellationToken: ct));

            return new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        }

        public async Task UpdateProductAllegroCategory(int productId, int categoryId, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();
            connection.Open();
            var affectedRows = await connection.ExecuteAsync(
                "RolmarProducts_UpdateDefaultCategoryById",
                new
                {
                    ProductId = productId,
                    CategoryId = categoryId
                },
                commandType: CommandType.StoredProcedure,
                commandTimeout: 900);
        }

        public async Task UpdateProductAllegroCategory(string productCode, string categoryId, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();
            connection.Open();
            var affectedRows = await connection.ExecuteAsync(
                "RolmarProducts_UpdateDefaultCategoryByCode",
                new
                {
                    ProductCode = productCode,
                    CategoryId = categoryId
                },
                commandType: CommandType.StoredProcedure, commandTimeout: 900);
        }

        public async Task<List<RolmarProduct>> GetProductsToUpload(int minProductStock, decimal minProductPrice, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();
            connection.Open();
            var productDict = new Dictionary<int, RolmarProduct>();

            await connection.QueryAsync<
                RolmarProduct,
                ProductSpecification,
                ProductParameter,
                ProductApplication,
                ProductPackage,
                RolmarProduct>(
                "RolmarProducts_GetToUpload",
                (product, spec, param, application, package) =>
                {
                    if (!productDict.TryGetValue(product.Id, out var existing))
                    {
                        existing = product;
                        existing.Specifications = new List<ProductSpecification>();
                        existing.Parameters = new List<ProductParameter>();
                        existing.Applications = new List<ProductApplication>();
                        existing.Packages = new List<ProductPackage>();

                        productDict.Add(existing.Id, existing);
                    }

                    if (spec?.Id > 0 && !existing.Specifications!.Any(s => s.Id == spec.Id))
                        existing.Specifications!.Add(spec);

                    if (param?.Id > 0 && !existing.Parameters.Any(p => p.Id == param.Id))
                        existing.Parameters.Add(param);

                    if (application?.Id > 0 && !existing.Applications.Any(p => p.Id == application.Id))
                        existing.Applications.Add(application);

                    if (package?.Id > 0 && !existing.Packages.Any(p => p.Id == package.Id))
                        existing.Packages.Add(package);

                    return existing;
                },
                new
                {
                    MinProductStock = minProductStock,
                    MinProductPrice = minProductPrice,
                    IntegrationCompany = _service.Company,
                    Account = _service.Account,
                    Categories = CategoriesFilter(),
                    RequireDetails = _pipeline.RequireProductDetails,
                    // Parametry produktu daje produkt z katalogu, a obowiązkowych parametrów oferty
                    // kategoria może nie mieć wcale - produkt bez wierszy parametrów też idzie do wystawienia.
                    RequireParameters = !_service.ProductParametersFromCatalog
                },
                splitOn: "Id,Id,Id,Id",
                commandTimeout: 900,
                commandType: CommandType.StoredProcedure
            );

            // Oferta powstaje w kategorii domyślnej - parametry z innych kategorii produktu tu nie pasują.
            foreach (var product in productDict.Values)
                product.Parameters = ParameterFallbacks.ForCategory(product.Parameters, product.DefaultAllegroCategory, product.DefaultAllegroCategory);

            return productDict.Values.ToList();
        }

        public async Task<int> UpdateProductStockBatchAsync(IReadOnlyCollection<ProductStockUpdate> items, CancellationToken ct)
        {
            if (items == null || items.Count == 0)
                return 0;

            var table = new DataTable();
            table.Columns.Add("Code", typeof(string));
            table.Columns.Add("Stock", typeof(int));

            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.Code))
                    continue;

                table.Rows.Add(item.Code, item.Stock);
            }

            if (table.Rows.Count == 0)
                return 0;

            using var connection = _context.CreateConnection();
            connection.Open();

            return await connection.ExecuteScalarAsync<int>(
                new CommandDefinition(
                    "RolmarProducts_UpdateStockBatch",
                    new
                    {
                        IntegrationCompany = _service.Company,
                        Items = table.AsTableValuedParameter("dbo.ProductStockType")
                    },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 900,
                    cancellationToken: ct));
        }

        private string? CategoriesFilter() => CategoryFilter.ToJson(_appSettings.GetConfiguredCategories(_service.Company));

        private string FixName(string name, string code, string? supplierName, List<string>? rootBrands = null, List<string>? crossNumbers = null)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                bool jagRemoved = false;

                name = name.Replace("ORYGINAL", "", StringComparison.OrdinalIgnoreCase);
                name = name.Replace("ORYGINAŁ", "", StringComparison.OrdinalIgnoreCase);

                // 1. Remove JAG variants
                name = Regex.Replace(
                    name,
                    @"\bJAG(?=[0-9\-])[\w\-/]*",
                    m =>
                    {
                        jagRemoved = true;
                        return "";
                    },
                    RegexOptions.IgnoreCase
                );

                // Collapse multiple spaces
                name = Regex.Replace(name, @"\s+", " ").Trim();

                string? rest = null;
                string? extractedCode = null;

                var words = name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

                // Extract code: first word containing digits anywhere
                var codeMatch = Regex.Match(name, @"\b[0-9A-Za-z]*\d[0-9A-Za-z./-]*\b");
                if (codeMatch.Success)
                {
                    extractedCode = codeMatch.Value;

                    // Remove extracted code from name but preserve word order
                    var restWords = name.Split(' ').Where(w => !string.Equals(w, extractedCode, StringComparison.OrdinalIgnoreCase)).ToList();
                    rest = string.Join(" ", restWords);
                }
                else
                {
                    // fallback if no code detected
                    if (words.Length > 1)
                    {
                        extractedCode = "";
                        rest = string.Join(" ", words);
                    }
                    else
                    {
                        extractedCode = "";
                        rest = name;
                    }
                }

                // 3. Append CodeGaska if JAG removed or short name
                bool codeGaskaAppended = (jagRemoved || rest.Split(' ').Length < 3) && !string.IsNullOrWhiteSpace(code);

                // 4. Insert root brands at the end of descriptor, before code
                var descriptorWords = rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();

                if (rootBrands != null && rootBrands.Count > 0)
                {
                    foreach (var brand in rootBrands.Where(b => !string.IsNullOrWhiteSpace(b)))
                    {
                        if (!descriptorWords.Any(w => string.Equals(w, brand, StringComparison.OrdinalIgnoreCase)))
                            descriptorWords.Add(brand);
                    }
                }

                // 5. Rebuild final name: descriptor + root brands + extracted code + CodeGaska
                var nameParts = new List<string>();
                if (descriptorWords.Any())
                    nameParts.Add(string.Join(" ", descriptorWords));

                var jagRegex = new Regex(@"\bJAG(?=[0-9\-])[\w\-/]*", RegexOptions.IgnoreCase);

                if (jagRemoved && jagRegex.IsMatch(code))
                {
                    // Filter out crossnumbers that match the JAG regex
                    var validCrossNumbers = crossNumbers?
                        .Where(cn => !string.IsNullOrWhiteSpace(cn) && !jagRegex.IsMatch(cn))
                        .Take(2) // only consider up to 2
                        .ToList() ?? new List<string>();

                    if (validCrossNumbers.Any())
                    {
                        // Try adding both if possible, otherwise one, respecting 75-char limit
                        var tempName = string.Join(" ", nameParts);
                        string withTwo = $"{tempName} {string.Join(" ", validCrossNumbers)}".Trim();
                        string withOne = $"{tempName} {validCrossNumbers.First()}".Trim();

                        if (withTwo.Length <= 75)
                            nameParts.AddRange(validCrossNumbers);
                        else if (withOne.Length <= 75)
                            nameParts.Add(validCrossNumbers.First());
                        // else: don't add any
                    }
                }
                else if (codeGaskaAppended)
                {
                    // Default behavior: add code
                    nameParts.Add(code);
                }

                if (!string.IsNullOrWhiteSpace(extractedCode))
                    nameParts.Add(extractedCode);

                name = string.Join(" ", nameParts).Trim();

                var newWords = name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToArray();

                // 4. If CodeGaska is in the name AND <3 words → add SupplierName or 'a'
                if (codeGaskaAppended && newWords.Length < 3)
                {
                    var firstCross = crossNumbers?.FirstOrDefault() ?? "";
                    if (!string.IsNullOrWhiteSpace(supplierName))
                    {
                        name = $"{name} {supplierName}".Trim();
                    }
                    else
                    {
                        name = $"{name} {firstCross}".Trim();
                    }
                }

                newWords = name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToArray();
                if (newWords.Length < 3)
                {
                    name = $"{name} a".Trim();
                }

                if (newWords.Length < 13)
                {
                    var suffix = (crossNumbers?.LastOrDefault() ?? code)?.Trim();
                    var hasSuffixAlready = !string.IsNullOrWhiteSpace(suffix) &&
                        name.Contains(suffix, StringComparison.OrdinalIgnoreCase);
                    var hasJagAlready = name.Contains(" JAG", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith("JAG", StringComparison.OrdinalIgnoreCase);

                    if (!hasSuffixAlready && !hasJagAlready && !string.IsNullOrWhiteSpace(suffix))
                    {
                        name = $"{name} {suffix} JAG".Trim();
                    }
                }

                // Insert space inside words longer than or equal to 30 characters
                name = Regex.Replace(name, @"\S{30,}", m =>
                {
                    var word = m.Value;

                    // Try to find a natural split near position 30
                    int splitPos = -1;

                    // look for separator between 20 and 35 chars
                    for (int i = Math.Min(35, word.Length - 1); i >= Math.Max(20, 1); i--)
                    {
                        if (word[i] == '-' || word[i] == '/' || word[i] == '_' || word[i] == '.')
                        {
                            splitPos = i + 1;
                            break;
                        }
                    }

                    // fallback: hard split at 30
                    if (splitPos == -1)
                        splitPos = 30;

                    return word.Substring(0, splitPos) + " " + word.Substring(splitPos);
                });

                // 5. If longer than 75 chars → remove last words until < 75
                while (name.Length > 75)
                {
                    var parts = name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                    if (parts.Count <= 1) break; // stop if only 1 word left
                    parts.RemoveAt(parts.Count - 1);
                    name = string.Join(" ", parts);
                }
            }
            return name;
        }

        public async Task UpdateCompatibilitySet(int productId, bool value, CancellationToken ct)
        {
            var sql = @"
                UPDATE RolmarProducts
                SET BuildCompatibilitySet = @Value
                WHERE Id = @ProductId;";

            using var conn = _context.CreateConnection();
            conn.Open();
            await conn.ExecuteAsync(sql, new { Value = value, ProductId = productId });
        }

        public async Task<List<RolmarProduct>> GetAllProducts(CancellationToken ct)
        {
            using var connection = _context.CreateConnection();
            connection.Open();

            var products = await connection.QueryAsync<RolmarProduct>(
                "RolmarProducts_GetAll",
                new { IntegrationCompany = _service.Company },
                commandTimeout: 900,
                commandType: CommandType.StoredProcedure);

            return products.ToList();
        }

        public async Task MarkAllegroSearched(IEnumerable<int> productIds, CancellationToken ct)
        {
            var table = new DataTable();
            table.Columns.Add("ProductId", typeof(int));

            foreach (var id in productIds.Distinct())
                table.Rows.Add(id);

            if (table.Rows.Count == 0)
                return;

            using var connection = _context.CreateConnection();

            await connection.ExecuteAsync(
                "RolmarProducts_MarkAllegroSearched",
                new { ProductIds = table.AsTableValuedParameter("dbo.ProductIdList") },
                commandType: CommandType.StoredProcedure,
                commandTimeout: 900);
        }

        public async Task<List<RolmarProduct>> GetNotExistingProductsInAllegro(CancellationToken ct)
        {
            using var connection = _context.CreateConnection();
            connection.Open();

            var products = await connection.QueryAsync<RolmarProduct>(
                "RolmarProducts_GetWithoutAllegroId",
                new { IntegrationCompany = _service.Company },
                commandTimeout: 900,
                commandType: CommandType.StoredProcedure);

            return products.ToList();
        }

        public async Task UpdateProductAllegroId(int productId, string? allegroProductId, string allegroCategoryId, string? allegroName, CancellationToken ct)
        {
            using var connection = _context.CreateConnection();
            connection.Open();

            await connection.ExecuteAsync(
                "RolmarProducts_UpdateAllegroId",
                new { AllegroId = allegroProductId, ProductId = productId, CategoryId = allegroCategoryId, AllegroName = allegroName },
                commandType: CommandType.StoredProcedure,
                commandTimeout: 900);
        }
    }
}