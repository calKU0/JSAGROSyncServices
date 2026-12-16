-- Opisy ofert JSAGRO (także Rolmar) pobiera krok "Allegro offer details" serwisu JSAGRO-Gąska - tylko raz,
-- dla ofert bez znacznika DetailsFetchedAt. Po zmianie treści oferty przez nasze serwisy opis w bazie
-- zostawał stary, a z niego korzysta m.in. serwis InPost.
--
-- 1. Gdy aktualizacja wysłała na Allegro inną treść niż poprzednio (zmienił się skrót treści), oferta
--    traci znacznik i jej szczegóły (opis, atrybuty) zostaną pobrane ponownie.
-- 2. Ponowne pobranie najpierw usuwa stare opisy i atrybuty oferty - procedury tylko dopisywały wiersze.

CREATE OR ALTER PROCEDURE dbo.AllegroOffers_DeleteDetailRows
    @OfferIds dbo.OfferIdList READONLY
AS
BEGIN
    SET NOCOUNT ON;

    DELETE d
    FROM dbo.AllegroOfferDescriptions d
    JOIN @OfferIds i ON i.OfferId = d.OfferId;

    DELETE a
    FROM dbo.AllegroOfferAttributes a
    JOIN @OfferIds i ON i.OfferId = a.OfferId;
END
GO

CREATE OR ALTER PROCEDURE dbo.AllegroOfferContentHashes_Save
    @Account INT,
    @Items NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;

    CREATE TABLE #Items (OfferId NVARCHAR(128) NOT NULL PRIMARY KEY, Hash NVARCHAR(64) NULL);

    INSERT INTO #Items (OfferId, Hash)
    SELECT OfferId, MAX(Hash)
    FROM OPENJSON(@Items) WITH (OfferId NVARCHAR(128) '$.OfferId', Hash NVARCHAR(64) '$.Hash')
    WHERE OfferId IS NOT NULL
    GROUP BY OfferId;

    -- Treść oferty na Allegro się zmieniła - opis i atrybuty w bazie trzeba pobrać ponownie.
    UPDATE o
    SET DetailsFetchedAt = NULL
    FROM dbo.AllegroOffers o
    JOIN dbo.AllegroOfferContentHashes h ON h.OfferId = o.Id
    JOIN #Items i ON i.OfferId = h.OfferId
    WHERE i.Hash IS NOT NULL
      AND h.ContentHash <> i.Hash
      AND o.DetailsFetchedAt IS NOT NULL;

    DELETE h
    FROM dbo.AllegroOfferContentHashes h
    JOIN #Items i ON i.OfferId = h.OfferId
    WHERE i.Hash IS NULL;

    UPDATE h
    SET ContentHash = i.Hash, Account = @Account, SentAt = SYSUTCDATETIME()
    FROM dbo.AllegroOfferContentHashes h
    JOIN #Items i ON i.OfferId = h.OfferId
    WHERE i.Hash IS NOT NULL;

    INSERT INTO dbo.AllegroOfferContentHashes (OfferId, Account, ContentHash, SentAt)
    SELECT i.OfferId, @Account, i.Hash, SYSUTCDATETIME()
    FROM #Items i
    WHERE i.Hash IS NOT NULL
      AND NOT EXISTS (SELECT 1 FROM dbo.AllegroOfferContentHashes h WHERE h.OfferId = i.OfferId);

    DELETE h
    FROM dbo.AllegroOfferContentHashes h
    WHERE h.Account = @Account
      AND NOT EXISTS (SELECT 1 FROM dbo.AllegroOffers o WHERE o.Id = h.OfferId);
END
GO
