-- Kategoria InPost ustalona po odrzuceniu kategorii przez walidację InPost (CATEGORY_INCORRECT).
--
-- Niektóre produkty stoją na Allegro w kategorii, która do nich nie pasuje (np. szczypce i nasadki
-- Waryński w "Części do maszyn rolniczych"). InPost zostawia taką ofertę w PENDING z błędem
-- CATEGORY_INCORRECT. Serwis szuka wtedy kategorii w podpowiedziach InPost (offers/hint, po nazwie
-- produktu) i zapisuje ją tutaj - kolejne cykle używają jej zamiast kategorii wynikającej z Allegro.

IF COL_LENGTH('dbo.InPostOffers', 'CategoryOverride') IS NULL
    ALTER TABLE dbo.InPostOffers ADD CategoryOverride NVARCHAR(64) NULL;
GO

CREATE OR ALTER PROCEDURE dbo.InPostOffers_GetTracked
    @Account INT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT AllegroOfferId, ExternalId, InPostOfferId, LastCommandId, Status, Price, Stock, ContentHash,
           PendingPrice, PriceCommandId, PendingStock, StockCommandId, ValidationErrors, CategoryOverride
    FROM dbo.InPostOffers
    WHERE Account = @Account;
END
GO

CREATE OR ALTER PROCEDURE dbo.InPostOffers_SetCategoryOverride
    @AllegroOfferId NVARCHAR(128),
    @CategoryOverride NVARCHAR(64)
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.InPostOffers
    SET CategoryOverride = @CategoryOverride, UpdatedAt = SYSUTCDATETIME()
    WHERE AllegroOfferId = @AllegroOfferId;
END
GO
