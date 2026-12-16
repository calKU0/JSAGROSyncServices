-- Kategorie InPost odrzucone już dla oferty (CATEGORY_INCORRECT), rozdzielone średnikiem.
--
-- Sama CategoryOverride pamiętała tylko ostatnią kategorię z podpowiedzi InPost. Gdy InPost odrzucił
-- i ją, serwis wybierał z podpowiedzi poprzednią (też już odrzuconą) - i tak w kółko, np.
-- "Pozostałe narzędzia" <-> "Pasy narzędziowe". Teraz kolejna podpowiedź pomija wszystkie odrzucone.

IF COL_LENGTH('dbo.InPostOffers', 'RejectedCategories') IS NULL
    ALTER TABLE dbo.InPostOffers ADD RejectedCategories NVARCHAR(MAX) NULL;
GO

CREATE OR ALTER PROCEDURE dbo.InPostOffers_GetTracked
    @Account INT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT AllegroOfferId, ExternalId, InPostOfferId, LastCommandId, Status, Price, Stock, ContentHash,
           PendingPrice, PriceCommandId, PendingStock, StockCommandId, ValidationErrors, CategoryOverride,
           RejectedCategories
    FROM dbo.InPostOffers
    WHERE Account = @Account;
END
GO

CREATE OR ALTER PROCEDURE dbo.InPostOffers_SetCategoryOverride
    @AllegroOfferId NVARCHAR(128),
    @CategoryOverride NVARCHAR(64),
    @RejectedCategories NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.InPostOffers
    SET CategoryOverride = @CategoryOverride,
        RejectedCategories = COALESCE(@RejectedCategories, RejectedCategories),
        UpdatedAt = SYSUTCDATETIME()
    WHERE AllegroOfferId = @AllegroOfferId;
END
GO

-- Zdjęcia odrzucone przez InPost (IMAGE_NOT_FOUND: za małe, niedostępne) - adresy rozdzielone nową linią.
-- Serwis pomija je przy kolejnych wysyłkach oferty.
IF COL_LENGTH('dbo.InPostOffers', 'RejectedImages') IS NULL
    ALTER TABLE dbo.InPostOffers ADD RejectedImages NVARCHAR(MAX) NULL;
GO

CREATE OR ALTER PROCEDURE dbo.InPostOffers_GetTracked
    @Account INT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT AllegroOfferId, ExternalId, InPostOfferId, LastCommandId, Status, Price, Stock, ContentHash,
           PendingPrice, PriceCommandId, PendingStock, StockCommandId, ValidationErrors, CategoryOverride,
           RejectedCategories, RejectedImages
    FROM dbo.InPostOffers
    WHERE Account = @Account;
END
GO

CREATE OR ALTER PROCEDURE dbo.InPostOffers_SetRejectedImages
    @AllegroOfferId NVARCHAR(128),
    @RejectedImages NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.InPostOffers
    SET RejectedImages = @RejectedImages, UpdatedAt = SYSUTCDATETIME()
    WHERE AllegroOfferId = @AllegroOfferId;
END
GO
