-- Ponowna weryfikacja powiązań z katalogiem Allegro nowymi regułami.
--
-- Przewód pompy wody 34821422U stał pod produktem z katalogu, który był zestawem czterech przewodów z opaskami
-- (ten sam EAN, nasz numer w "Numerze katalogowym oryginału", zestaw opisany tylko w opisie i na zdjęciu).
-- Weryfikacja odrzuca teraz zestaw podpięty pod pojedynczą część i zamienia powiązanie stojące na samym EAN-ie,
-- gdy katalog ma produkt z naszym numerem w "Numerze katalogowym części".
--
-- Żeby rozpoznać, że nasz towar sam jest kompletem, weryfikacja dostaje jednostkę i opis produktu.
-- Wszystkie powiązania tracą znacznik weryfikacji - każde zostanie sprawdzone ponownie (porcjami, w limicie czasu
-- cyklu), a nie dopiero po 30 dniach od poprzedniego sprawdzenia.

CREATE OR ALTER PROCEDURE dbo.RolmarProducts_GetLinksToVerify
    @IntegrationCompany INT,
    @RecheckAfterDays INT = 30,
    @Top INT = 50000
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TOP (@Top)
        Id, Code, CustomerCode, Name, Ean, SupplierName, Substitutes, AllegroId, DefaultAllegroCategory,
        Unit, LEFT(Description, 4000) AS Description
    FROM dbo.RolmarProducts
    WHERE IntegrationCompany = @IntegrationCompany
      AND NULLIF(AllegroId, '') IS NOT NULL
      AND (AllegroIdVerifiedAt IS NULL
           OR AllegroIdVerifiedAt < DATEADD(DAY, -@RecheckAfterDays, SYSUTCDATETIME()))
    ORDER BY CASE WHEN AllegroIdVerifiedAt IS NULL THEN 0 ELSE 1 END, AllegroIdVerifiedAt, Id;
END
GO

UPDATE dbo.RolmarProducts
SET AllegroIdVerifiedAt = NULL
WHERE AllegroIdVerifiedAt IS NOT NULL;
GO
